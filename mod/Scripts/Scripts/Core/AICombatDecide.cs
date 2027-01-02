// AICombatDecide — 전투 스크립트 2a-1: the decision points of a fight, each in ONE named place, so that a model call
// (the yes/no question, stage 3 / 5) can be slotted in later without searching (the user's direction). Unity-free (CSF).
// design 3.1 (the rules code decides first), 3.2 (the interim rule at Q1's place), 2.4 (the enemy that cannot be avoided).
//
//   EngageRule   design 3.1 교전 rows: does the code itself decide whether to fight this enemy?
//   InterimRule  design 3.2: Q1's place before the question exists — fight an enemy that can be dodged, else leave
//   Engage       = EngageRule, else InterimRule.            ← stage 3: Q1 "이 몬스터를 정리하고 갈까?" goes here instead of the interim rule
//   EscapeRule   design 3.1 이탈 rows: does the code itself decide to leave (or to stay in) the fight under way?
//   Escape       = EscapeRule, else stay.                   ← stage 5: Q2 "이 싸움을 그만두고 빠질 것인가?" goes here
//   Acts         whether a "leave" acts now: a leave for a HEALTH reason waits for CombatScriptParams.InterimReleaseOn
//                (1b-2: off — the user decides again after seeing the hit rates; 2026-11-15 사용자 결정 "켬": on, so a health
//                leave acts too — it runs away, or fights on when it cannot flee); the others act
//   PickWeapon   (2b, design 2.5) the melee weapon the body holds: of the unbroken melee weapons AND damaging tools of the
//                hotbar and the bag, the one with the shortest expected time to kill the target (swings at the spread's
//                low end × the swing's seconds)
//   EatRule      (2b, the user's rule replacing design 3.1's 먹기 rows) eat whenever a food on hand heals no more than the
//                missing health (no waste), unless its heal runs > 2 s; in a safe gap when a threat is near. No leave.
//   FoodHeal / PickFood  (2b) a food's full heal by the game's rules; the largest that fits
//   EatGap       (2b, design 2.5) a safe gap for the eat: no wind-up / hit on its way, outside the zone or its cooldown runs
// Leave (2a-2) = the script runs away (design 5.6: S/AICombatFlee.cs); with no way to run ('cannot flee') a health leave
// fights on and any other leave lets the fight go to the decision model (1b's behaviour). The one place is
// CombatScriptSkill.Leave / AICombatScript.Hook's pass.
// The numbers are CombatScriptParams (one place). Several enemies (5): the rows that need them get their facts then.
using System;
using System.Collections.Generic;

public struct CombatCall
{
    public bool Decided;     // a rule decided (false: no rule — the caller's next step decides)
    public bool Fight;       // fight on / take it (false: leave)
    public bool Health;      // the leave is for a health reason (one hit can down me, it cannot be dodged): acts only with InterimReleaseOn (on since 2026-11-15)
    public string Rule;      // the row's name (the record and the lines)
    public string Why;       // a sentence for the release reason
    public bool NoFlee;      // 2a-2 검수 M1: this leave hands the fight to the decision model as 2a-1 did (no running away)
    public bool Unwinnable;  // full-HP one-hit-down or zero-damage foe
    public string UnwinnableFoe;
    public static CombatCall None => new CombatCall { Rule = "", Why = "" };
}

public struct CombatEngageFacts
{
    public bool HasWeapon;           // a usable melee weapon or damaging tool in the hotbar or the bag (2b: the fight's weapon, PickWeapon)
    public bool OtherArms;           // 2a-2 검수 M1 / 2b: no melee weapon nor usable tool, but an unbroken ranged weapon / tome in the hotbar or the bag
    public bool Boss;                // the threat is a boss
    public bool BossAllowed;         // the boss is explicitly allowed for boss combat
    public bool NoDamage;            // a swing deals nothing to it
    public int HitsToKill, HitsICanTake;   // int.MaxValue = unknown
    public CombatAvoid Avoid;
    public bool CannotFlee;          // design 3.1 '달아날 수 없음' (2a-2: CannotFleeNow in S/AICombatRules.cs — held 15 s once true)
    public bool Pursued;             // '달아날 수 없음' ④: a ranged chaser's shots would down me in the flight (PursuedNow in S/AICombatRules.cs — held 15 s once true); the health row only
    public bool OnlyOthers;          // the threat only targets the host or a mate (stage 5 takes such fights; the row is here)
    public float HpRatio;            // my health / max (the recovery full-HP check)
    public bool RecoveryWait;        // waiting to recover after a health-based escape
    public int MaxHpHitsICanTake;    // full-HP hits-to-down against this foe (<= 0 or int.MaxValue means uncomputed)
    public bool RangedKiteOk;        // safe ranged one-hit kiting conditions met (straight-shot ranged arm, open line, avoidable non-ranged non-boss foe)
    public bool OtherThreats;        // true when another active threat besides this target remains
    public bool ImminentHit;         // true when an incoming attack is about to land before a 1-swing finish can complete
    public bool BaseFight;           // true when fighting a non-boss main-base foe (latched per entity)
    public bool BossRetreatDisengage;
    public bool HasHpFrac;
    public float HpFrac;
    public bool HasPotionCount;
    public int InstantPotionsLeft;
    public bool HasReadyInstantPotion;
    public bool InPotionSettle;
    public int DownedAllies;
}

public struct CombatEscapeFacts
{
    public int Threats;              // threat enemies (the last heavy observation)
    public int TargetHitsToKill;     // the target's
    public int WorstHitsICanTake;    // the lowest hitsICanTake among the threats (one enemy: the target's)
    public int SumHitsToKill;        // Σ hitsToKill of the threats (one enemy: the target's)
    public bool WeaponBroken, OtherWeapon;   // 2b: OtherWeapon = another melee candidate (MeleeArm) in the hotbar or the bag
    public bool CannotFlee;          // 2a-2: design 3.1 '달아날 수 없음' — a leave is no way out then
    public bool Pursued;             // '달아날 수 없음' ④ (as CombatEngageFacts.Pursued): the health leave stays
    public bool HasEngageClock;      // true while an active engage clock is running (false keeps HeldLeave compatibility)
    public float EngageElapsed;      // seconds elapsed since engage clock started
    public bool NewFoeOneHitDown;    // true if a newly joined foe put me in one-hit-down danger at its join transition
    public bool RangedKiteSafe;      // true while ranged one-hit kiting safety invariants remain intact
    public bool OthersIn;            // true when ManyEscape merged additional threats targeting me
    public bool ImminentHit;         // true when an incoming attack is about to land before a 1-swing finish can complete
    public bool OverlapFatal;        // multi-threat only: confirmed overlapping attacks within next action window reach >= HP with no shared sidestep
    public string OverlapWhy;
    public bool ExitClosing;         // multi-threat only: surrounding threats are closing the last open escape direction
    public string ExitClosingWhy;
    public bool DangerReopened;      // true when a <=2-hit cannot-flee probe found a valid exit route this tick
    public bool BaseFight;           // true when fighting a non-boss main-base foe (latched per entity)
    public bool NoDamage;            // true when current weapon/bare-hand deals zero damage to target
    public bool HasHpFrac;
    public float HpFrac;
    public bool HasPotionCount;
    public int InstantPotionsLeft;
    public bool HasReadyInstantPotion;
    public bool InPotionSettle;
    public int DownedAllies;
}

public struct GuardHelpStopFacts
{
    public int WorstHitsICanTake;
    public float EngageElapsed;
    public bool RangedKiteOnly;
    public bool BaseFight;
    public bool HasHpFrac;
    public float HpFrac;
    public bool HasPotionCount;
    public int InstantPotionsLeft;
    public bool HasReadyInstantPotion;
    public bool InPotionSettle;
    public int DownedAllies;
}

// P1a (전투 전종 설계 3.5.1-3): the leave check of a fight the script does not hold (made by S/AICombatRules.cs) — the worst threat,
// its one hit and where it comes from (`taken src=`), my health, the counts, the target, the rule's call
public struct CombatLeaveFacts
{
    public bool Leave; public CombatCall Call;
    public string Worst; public int WorstId, OneHit; public string Src;
    public int Hp, HitsICanTake, HitsToKill, TargetId, Threats;
    public int MaxHpHitsICanTake; public bool WorstIsBoss;
    public string Text()
    {
        string n(int v) => v == int.MaxValue ? "?" : v.ToString();
        return $"worst={Worst ?? "-"} oneHit={OneHit} src={Src ?? "-"} hp={Hp} hitsICanTake={n(HitsICanTake)} hitsToKill={n(HitsToKill)} threats={Threats}";
    }
}

// 2b: one carried item as the weapon pick sees it (S/AICombatArms.cs reads them: hotbar 0-9 and the bag)
public struct CombatArm
{
    public int Slot;                 // the main inventory slot (0-9 hotbar, 10.. bag)
    public string Id, Type;          // ObjectID and ObjectType names
    public bool Broken;
    public int Base;                 // the base damage (the game data; <= 0 unknown)
    public bool HasStats; public float StatsPerHit;   // AIVitals.HitStats of it
    public float SwingSeconds;       // its swing's length seen (AIMotion.CooldownOf), else 0 (= CombatScriptParams.SwingSeconds)
    public bool Current;             // the body holds it now (this fight's seen swings are its)
    public int SeenSum, SeenN;       // … my hits on the target in this fight
}

// 2b: what the eat rows read (S/AICombatScriptSkill.Kit.cs fills it every RuleSeconds of the fighting body)
public struct CombatEatFacts
{
    public bool HasFood;             // a healing food in the hotbar or the bag
    public int Missing;              // max health (with conditions) − health
    public int DotNow;               // remaining expected burn/DoT damage added when picking food
    public int FoodHeal;             // the full heal of the food PickFood chose (0: none fits without waste)
    public int SmallestHeal;         // the smallest full heal among the foods (for the line)
    public string PotionWhy;         // 전투 물약 (2026-11-25): why a potion was drunk or kept (AICombatDecide.PickFoodOrPotion; null / "": no potion on hand fits)
    public float BuffLeft;           // seconds left of the chosen food's heal condition running on me (0: none)
    public bool FoodHot;             // 실기 결함 5: the chosen food heals over time (its BuffLeft was read); an instant one's BuffLeft is 0 by design (not read)
    public bool FoodMed;             // whether the chosen food is a potion or medicine drink
    public bool Attached;            // the nearest threat is within EatNearTiles with no wall between
    public bool ChargeDanger; public string ChargeDangerWhy;   // an unblocked charger threat is in anticipation or charging
    public bool Gap; public string GapWhy;   // EatGap
}
// 검수 S4: one hotbar slot as the slot choice sees it (S/AICombatArms.ToHotbar fills it)
public struct CombatSlotItem
{
    public bool Empty;
    public bool Pinned;
    public bool Arm;                 // a weapon (any) or a tool (pick, sledge, drill, shovel, hoe, beam weapon)
    public bool Weapon;              // an actual *Weapon item (as opposed to non-weapon hand tools)
    public bool Broken;
    public bool Gear;                // helm, armour, ring, shield, bag, lantern, pouch, pet …
}
public enum CombatEatStep { Hold, Eaten, GiveUp }

// 2b: one healing food on hand (one entry per kind; S/AICombatArms.Foods)
public struct CombatFood
{
    public int Slot;                 // the first slot holding it (0-9 hotbar, 10.. bag)
    public string Id; public int Variation;
    public int Heal;                 // its full heal (AICombatDecide.FoodHeal)
    public bool HealsOverTime;       // it gives HealOverTime / HealOverTimePercentage (the buff row looks at those)
    public bool Medicine;            // 전투 물약 (2026-11-25, the user): a potion, or a drink that heals and fills no hunger (StepHealRule.IsMedicine) — kept, PickFoodOrPotion
    public int Amount;               // total carried count across hotbar and main bag slots for this (Id, Variation)
}
public struct CombatEatCall
{
    public bool Decided, Eat, Wait;  // a rule decided; eat now; (not decided to skip) wait for a safe gap
    public string Rule, Why;
}

public static class AICombatDecide
{
    static string N(int v) => v == int.MaxValue ? "?" : v.ToString();

    // True when the foe cannot be beaten by recovering HP alone (one-hit-down at full HP or zero damage).
    public static bool IsUnwinnableFlee(int maxHpHitsICanTake, bool noDamage, CombatScriptParams P)
    {
        if (P != null && P.Retreat.HitsFleeOff) return noDamage;
        return (maxHpHitsICanTake > 0 && maxHpHitsICanTake <= (P ?? CombatScriptParams.Default).OneHitDown) || noDamage;
    }

    // Returns whether recovery wait is satisfied: >= 4 hits-to-down, or >= 95% HP against a foe whose full-HP hits-to-down is under 4.
    public static bool RecoveryAllows(int curHitsICanTake, int maxHpHitsICanTake, float hpRatio, CombatScriptParams P)
    {
        if (P != null && P.Retreat.HitsFleeOff) return true;
        if (curHitsICanTake != int.MaxValue && curHitsICanTake >= P.RecoveryMinHitsICanTake) return true;
        if (curHitsICanTake == int.MaxValue || maxHpHitsICanTake == int.MaxValue || maxHpHitsICanTake <= 0 || hpRatio <= 0f) return false;
        return maxHpHitsICanTake < P.RecoveryMinHitsICanTake && hpRatio >= P.RecoveryFullHpRatio;
    }

    public static bool IsRecoveryFlight(CombatScriptState st, float now)
        => st != null && (st.IsFleeingNow || st.HoldNoStrike || st.BossFlee || st.FleePending(now));

    public static bool CanClearRecoveryInCombat(in CombatEngageFacts f, CombatScriptParams P)
    {
        if (f.HpRatio <= 0f || (f.Boss && !f.BossAllowed) || f.BossRetreatDisengage) return false;
        var retreat = P.Retreat;
        if (retreat.AllyDown >= 1 && f.DownedAllies >= retreat.AllyDown) return false;
        if (retreat.MinPotions >= 1 && f.HasPotionCount && !f.InPotionSettle && f.InstantPotionsLeft < retreat.MinPotions) return false;
        // A ready potion does not count as recovered HP.
        float hpFloor = retreat.HasExplicitHpPct ? retreat.HpFracThreshold : CombatRetreatPolicy.DefaultBossHpPct / 100f;
        if (!retreat.HpFleeOff && f.HpRatio <= hpFloor + 1e-4f) return false;
        return RecoveryAllows(f.HitsICanTake, f.MaxHpHitsICanTake, f.HpRatio, P);
    }

    private static bool TryPolicyRetreat(
        bool hasHpFrac, float hpFrac, bool hasPotCount, int potLeft, bool hasReadyPot, bool inPotionSettle, int downedAllies,
        CombatScriptParams P, string potWhySuffix, string hpWhySuffix, out CombatCall call)
    {
        if (P.Retreat.AllyDown >= 1 && downedAllies >= P.Retreat.AllyDown)
        {
            call = Leave("ally-down-retreat", $"아군 {downedAllies}명 쓰러짐(기준 ≥{P.Retreat.AllyDown}) — 함께 철수", true);
            return true;
        }
        if (P.Retreat.MinPotions >= 1 && hasPotCount && !inPotionSettle && potLeft < P.Retreat.MinPotions)
        {
            call = Leave("min-potions-flee", $"즉시 치유 물약 부족({potLeft}/{P.Retreat.MinPotions}개) — {potWhySuffix}", true);
            return true;
        }
        if (P.Retreat.HasExplicitHpPct && P.Retreat.HpPct > 0 && hasHpFrac && !hasReadyPot && !inPotionSettle
            && hpFrac > 0f && hpFrac <= P.Retreat.HpFracThreshold + 1e-4f)
        {
            call = Leave("hp-pct-flee", $"체력 부족({(int)Math.Round(hpFrac * 100f)}% ≤ {P.Retreat.HpPct}%) — {hpWhySuffix}", true);
            return true;
        }
        call = CombatCall.None;
        return false;
    }

    // Decides whether to help against a foe targeting only the host or a teammate.
    public static CombatCall GuardRule(in CombatEngageFacts f, CombatScriptParams P)
    {
        if (f.BaseFight)
        {
            if (f.Boss) return Leave("boss", "보스", false);
            if (f.NoDamage) return Leave("no-damage", "내 무기 피해가 들어가지 않음", false);
            return Fight("guard-help-base", "본 기지 안 — 호스트·동료를 노리는 적을 무조건 도움");
        }
        if (f.Boss || !f.HasWeapon || f.NoDamage)
            return Leave("guard-avoid", f.RecoveryWait ? "회복 대기 중 — 동료 돕기 보류" : "호스트·동료를 노리는 적 — 돕기 조건 미달", false);
        if (f.BossRetreatDisengage) return Leave("boss-retreat-disengage", "보스 철수 직후 동료 돕기 보류 — 안전 이탈", false);
        if (TryPolicyRetreat(f.HasHpFrac, f.HpFrac, f.HasPotionCount, f.InstantPotionsLeft, f.HasReadyInstantPotion, f.InPotionSettle, f.DownedAllies, P, "동료 지원 보류", "동료 지원 보류", out var policyCall))
            return policyCall;
        bool hitsOk = P.Retreat.HitsFleeOff
            || (f.HitsICanTake != int.MaxValue
                && (f.RecoveryWait ? RecoveryAllows(f.HitsICanTake, f.MaxHpHitsICanTake, f.HpRatio, P) : f.HitsICanTake >= P.GuardMinHitsICanTake));
        if (hitsOk) return Fight("guard-help", "호스트·동료를 노리는 적을 도움");
        if (!f.RecoveryWait && f.RangedKiteOk
            && f.HitsICanTake != int.MaxValue && f.HitsICanTake <= P.OneHitDown)
            return Fight("guard-help-ranged", "호스트·동료를 노리는 적을 원거리 안전 거리에서 도움");
        return Leave("guard-avoid", f.RecoveryWait ? "회복 대기 중 — 동료 돕기 보류" : "호스트·동료를 노리는 적 — 돕기 조건 미달", false);
    }

    // Returns whether safe ranged one-hit kiting can begin against a single avoidable non-ranged, non-boss enemy.
    public static bool RangedOneHitCanStart(
        bool hasRangedArm, bool rangedNoDamage, bool boss, bool foeRanged, CombatAvoid avoid,
        bool lineOpen, float dist, float shootMax, float zone, bool isCharger,
        int threatsTargetingMe, bool recoveryWait, CombatScriptParams P)
    {
        if (!hasRangedArm || rangedNoDamage || boss || foeRanged) return false;
        if (avoid != CombatAvoid.Avoidable) return false;
        if (!lineOpen || dist > shootMax) return false;
        if (threatsTargetingMe > 1 || recoveryWait) return false;
        return isCharger
            ? dist >= P.RangedOneHitChargeMinDist
            : dist > zone + P.RangedOneHitMinPad;
    }

    // Returns whether ongoing ranged one-hit kiting remains safe (caller checks RangedKiteOnly, ranged arm, cornered, and commit NoPlace).
    public static bool RangedOneHitCanKeep(
        int threats, bool foeRanged, bool isCharger, bool chargeSafePhase,
        float dist, float zone, float lineShutFor, CombatScriptParams P)
    {
        if (threats > 1 || foeRanged) return false;
        if (lineShutFor >= P.RangedOneHitLineShutSeconds) return false;
        return isCharger
            ? (chargeSafePhase || dist >= 1.5f)
            : dist > zone;
    }

    // Returns whether a pure mate-guard helper should stop due to one-hit danger immediately, or low hits-to-down after minimum engage time.
    // Under rangedKiteOnly, only the one-hit exception is governed by RangedOneHitCanKeep; existing 2-hit 10s stop remains enforced.
    public static bool GuardHelpStop(int worstHitsICanTake, float engageElapsed, CombatScriptParams P, bool rangedKiteOnly = false, bool baseFight = false)
    {
        if (baseFight) return false;
        if (P != null && P.Retreat.HitsFleeOff) return false;
        if (worstHitsICanTake == int.MaxValue) return false;
        if (rangedKiteOnly && worstHitsICanTake <= P.OneHitDown) return false;
        return worstHitsICanTake <= P.OneHitDown || (engageElapsed >= P.MinEngageSeconds && worstHitsICanTake <= P.EscapeMaxHitsToLeave);
    }

    // Evaluates mate-guard helper stop including ally-down, min-potions, explicit hp_pct, and hits-to-down policy rules.
    public static bool GuardHelpStop(in GuardHelpStopFacts f, CombatScriptParams P, out string why)
    {
        why = "";
        if (f.BaseFight) return false;
        var cp = P ?? CombatScriptParams.Default;
        if (cp.Retreat.AllyDown >= 1 && f.DownedAllies >= cp.Retreat.AllyDown)
        {
            why = $"아군 {f.DownedAllies}명 쓰러짐(기준 ≥{cp.Retreat.AllyDown}) — 함께 철수";
            return true;
        }
        if (cp.Retreat.MinPotions >= 1 && f.HasPotionCount && !f.InPotionSettle && f.InstantPotionsLeft < cp.Retreat.MinPotions)
        {
            why = $"즉시 치유 물약 부족({f.InstantPotionsLeft}/{cp.Retreat.MinPotions}개) — 지원 중단";
            return true;
        }
        if (cp.Retreat.HasExplicitHpPct && cp.Retreat.HpPct > 0 && f.HasHpFrac && !f.HasReadyInstantPotion && !f.InPotionSettle
            && f.HpFrac > 0f && f.HpFrac <= cp.Retreat.HpFracThreshold + 1e-4f)
        {
            why = $"체력 부족({(int)Math.Round(f.HpFrac * 100f)}% ≤ {cp.Retreat.HpPct}%) — 지원 중단";
            return true;
        }
        if (!cp.Retreat.HitsFleeOff && f.WorstHitsICanTake != int.MaxValue
            && !(f.RangedKiteOnly && f.WorstHitsICanTake <= cp.OneHitDown)
            && (f.WorstHitsICanTake <= cp.OneHitDown || (f.EngageElapsed >= cp.MinEngageSeconds && f.WorstHitsICanTake <= cp.EscapeMaxHitsToLeave)))
        {
            why = $"위험 체력({f.WorstHitsICanTake}대 버팀) — 지원 중단";
            return true;
        }
        return false;
    }

    // Decides whether to engage a threat based on weapon, boss, damage, mate-guard, pursuit, retreat policy, one-hit-down, and recovery wait rules.
    public static CombatCall EngageRule(in CombatEngageFacts f, CombatScriptParams P)
    {
        if (!f.HasWeapon && !f.BaseFight) return f.OtherArms ? new CombatCall { Decided = true, Fight = false, NoFlee = true, Rule = "no-melee", Why = "근접 무기·쓸 도구 없음(원거리 무기만 있음)" } : Leave("no-weapon", "쓸 무기가 없음(근접 무기·쓸 도구·원거리 무기 모두 없음, 가방 포함)", false);
        if (f.Boss && f.BossAllowed) return Fight("boss-allowed", "허용된 보스전");
        if (f.Boss) return Leave("boss", "보스", false);
        if (f.NoDamage) return Leave("no-damage", "내 무기 피해가 들어가지 않음", false);
        if (f.OnlyOthers) return GuardRule(f, P);
        if (f.BaseFight) return Fight("base-fight", "본 기지 안 적 — 무조건 교전");
        if (f.HitsToKill == 1 && !f.OtherThreats && !f.ImminentHit && !f.BossRetreatDisengage) return Fight("one-swing", "한 타면 잡음");
        if (f.CannotFlee) return Fight("cannot-flee", "달아날 수 없음");
        if (f.Pursued) return Fight("ranged-pursuit", "달아나는 동안 원거리 추격자의 탄에 쓰러짐 — 남아 싸움");
        if (f.BossRetreatDisengage) return Leave("boss-retreat-disengage", "보스 철수 직후 보스방 주변 적 교전 보류 — 안전 이탈", true);
        if (TryPolicyRetreat(f.HasHpFrac, f.HpFrac, f.HasPotionCount, f.InstantPotionsLeft, f.HasReadyInstantPotion, f.InPotionSettle, f.DownedAllies, P, "선제 도주", "선제 도주", out var policyCall))
            return policyCall;
        if (!P.Retreat.HitsFleeOff)
        {
            if (f.HitsICanTake <= P.OneHitDown)
            {
                if (f.RangedKiteOk)
                    return Fight("ranged-one-hit-kite", $"원거리 무기+열린 사선+회피 가능 적(버팀 {N(f.HitsICanTake)}대) — 거리 유지 사격");
                return Leave("one-hit-down", $"한 대에 쓰러질 수 있고(버팀 {N(f.HitsICanTake)}대) {N(f.HitsToKill)}타 남음", true);
            }
            if (f.RecoveryWait && !RecoveryAllows(f.HitsICanTake, f.MaxHpHitsICanTake, f.HpRatio, P))
                return Leave("recovery-wait-flee", $"회복 대기 중({N(f.HitsICanTake)}대에 쓰러짐) — 도주", true);
            if (f.HitsToKill <= P.InterimFinishHits && f.HitsICanTake >= 2 && f.Avoid != CombatAvoid.Unavoidable) return Fight("two-swings", $"{f.HitsToKill}타 남고 {N(f.HitsICanTake)}대 버팀");
        }
        return CombatCall.None;
    }

    // ---- design 3.2: Q1's place before the question. Fight an enemy that can be dodged; leave one that cannot (2.4).
    // ("a usable weapon" and "one hit can down me and it is not nearly dead" are EngageRule's rows, which come first.)
    // An enemy whose avoidability cannot be reckoned (a number not read) is fought, as 1b did.
    public static CombatCall InterimRule(in CombatEngageFacts f, CombatScriptParams P)
    {
        if (!P.Retreat.HitsFleeOff && f.Avoid == CombatAvoid.Unavoidable && f.HitsICanTake <= P.UnavoidableLeaveMaxHitsICanTake) return Leave("unavoidable", "이 적의 공격은 피하며 칠 수 없음", true);
        return Fight("interim", f.Avoid == CombatAvoid.Unknown ? "임시 규칙: 싸움(피할 수 있는지 셈 못 함)" : "임시 규칙: 피할 수 있는 적");
    }

    // ---- the engage decision point (design 3.0 / 3.1 / 3.2). STAGE 3: the yes/no question Q1 replaces InterimRule here.
    public static CombatCall Engage(in CombatEngageFacts f, CombatScriptParams P)
    {
        var c = EngageRule(f, P);
        return c.Decided ? c : InterimRule(f, P);
    }

    // Decides whether to leave or stay during combat using weapon state, 1-swing-left finish, flee blocks, retreat policy, engage clock, and hits-to-down.
    public static CombatCall EscapeRule(in CombatEscapeFacts f, CombatScriptParams P)
    {
        if (f.Threats <= 0) return Fight("no-threat", "위협 적 0");
        if (f.BaseFight)
            return f.NoDamage ? Leave("no-damage", "내 공격 피해가 들어가지 않음", false) : CombatCall.None;
        if (f.WeaponBroken && !f.OtherWeapon) return Leave("weapon-broken", "무기가 부서졌고 바꿀 근접 무기·도구가 없음(가방 포함)", false);
        if (f.TargetHitsToKill == 1 && (!f.OthersIn || f.SumHitsToKill <= 1) && !f.ImminentHit) return Fight("one-swing-left", "대상이 한 타 남음");
        if (f.CannotFlee) return Fight("cannot-flee", "달아날 수 없음");
        if (f.Pursued) return Fight("ranged-pursuit", "달아나는 동안 원거리 추격자의 탄에 쓰러짐 — 남아 싸움");
        if (TryPolicyRetreat(f.HasHpFrac, f.HpFrac, f.HasPotionCount, f.InstantPotionsLeft, f.HasReadyInstantPotion, f.InPotionSettle, f.DownedAllies, P, "선제 도주", "선제 도주", out var policyCall))
            return policyCall;
        if (P.Retreat.HitsFleeOff)
            return CombatCall.None;
        if (f.HasEngageClock && f.EngageElapsed < P.MinEngageSeconds && f.NewFoeOneHitDown)
            return Leave("new-foe-one-hit-down", "새 합류 적 1대에 쓰러짐 위험 — 즉시 도주", true);
        if (f.WorstHitsICanTake <= P.OneHitDown && !f.RangedKiteSafe)
            return Leave("one-hit-down", $"한 대에 쓰러질 수 있고(버팀 {N(f.WorstHitsICanTake)}대) {N(f.SumHitsToKill)}타 남음", true);
        bool multiThreat = f.OthersIn || f.Threats >= 2;
        if (multiThreat && f.OverlapFatal && !f.RangedKiteSafe)
            return Leave("overlap-fatal", string.IsNullOrEmpty(f.OverlapWhy) ? "다수 공격 중첩 치명 위험 — 즉시 도주" : f.OverlapWhy, true);
        if (multiThreat && f.ExitClosing && !f.RangedKiteSafe
            && f.WorstHitsICanTake != int.MaxValue && f.WorstHitsICanTake <= P.EscapeMaxHitsToLeave)
            return Leave("exit-closing", string.IsNullOrEmpty(f.ExitClosingWhy) ? "포위 악화·마지막 퇴로 상실 위험 — 즉시 도주" : f.ExitClosingWhy, true);
        if (f.DangerReopened && !f.RangedKiteSafe
            && f.WorstHitsICanTake != int.MaxValue && f.WorstHitsICanTake <= P.EscapeMaxHitsToLeave)
            return Leave("cannot-flee-reopened", $"위험 체력({f.WorstHitsICanTake}대 버팀) 중 탈출로 재개방 — 즉시 도주", true);
        if (f.HasEngageClock && f.EngageElapsed < P.MinEngageSeconds)
            return CombatCall.None;
        if (f.HasEngageClock && !f.RangedKiteSafe && f.WorstHitsICanTake <= P.EscapeMaxHitsToLeave && f.WorstHitsICanTake != int.MaxValue)
            return Leave("low-hits-escape", $"교전 {(int)Math.Round(P.MinEngageSeconds)}초 경과 후 {f.WorstHitsICanTake}대에 쓰러짐(≤{P.EscapeMaxHitsToLeave}대) — 도주", true);
        return CombatCall.None;
    }

    // Evaluates the unified one-hit leave check for fights not yet owned by the fighting body.
    public static CombatCall HeldLeave(int worstHitsICanTake, int targetHitsToKill, CombatScriptParams P)
        => HeldLeave(worstHitsICanTake, targetHitsToKill, 1, false, targetHitsToKill, false, false, P);

    public static CombatCall HeldLeave(int worstHitsICanTake, int targetHitsToKill, int threats, bool othersIn, int sumHitsToKill, bool imminentHit, bool rangedKiteSafe, CombatScriptParams P)
    {
        var c = EscapeRule(new CombatEscapeFacts
        {
            Threats = Math.Max(1, threats),
            TargetHitsToKill = targetHitsToKill,
            WorstHitsICanTake = worstHitsICanTake,
            SumHitsToKill = sumHitsToKill,
            OthersIn = othersIn,
            ImminentHit = imminentHit,
            RangedKiteSafe = rangedKiteSafe,
        }, P);
        return c.Decided && !c.Fight && c.Rule == "one-hit-down" ? c : CombatCall.None;
    }
    // Combines the target's escape facts with other threats targeting this character.
    // A still-living 1-swing target stays in the threat set; only targetGone removes it.
    public static CombatEscapeFacts ManyEscape(in CombatEscapeFacts one, int othersWorstHitsICanTake, int othersSumHitsToKill, int others, bool targetGone = false)
    {
        if (others <= 0) return one;
        var f = one;
        bool done = targetGone;
        f.WorstHitsICanTake = done ? othersWorstHitsICanTake : Math.Min(one.WorstHitsICanTake, othersWorstHitsICanTake);
        long sum = (done ? 0L : one.SumHitsToKill) + (long)othersSumHitsToKill;
        f.SumHitsToKill = sum >= int.MaxValue ? int.MaxValue : (int)sum;
        f.TargetHitsToKill = targetGone ? f.SumHitsToKill : one.TargetHitsToKill;
        f.Threats = Math.Max(one.Threats, others + 1);
        f.OthersIn = true;
        return f;
    }
    public static bool TargetDone(int targetHitsToKill, bool targetGone) => targetGone;
    // 3.5.1-1: the worst one hit among the threats that target me (the largest; not summed — 사용자 결정 D3 '가')
    public static int WorstIndex(IReadOnlyList<int> oneHits)
    {
        int k = -1;
        if (oneHits != null) for (int i = 0; i < oneHits.Count; i++) if (oneHits[i] > 0 && (k < 0 || oneHits[i] > oneHits[k])) k = i;
        return k;
    }
    // 3.5.1-3 (B1-d): the target's swings left by a READ-ONLY weapon pick (nothing is moved): the pick's swing at the spread's low
    // end; no candidate → int.MaxValue (no weapon is a leave by itself)
    public static int PeekHitsToKill(IReadOnlyList<CombatArm> arms, int foeHp, in CombatMyEffects me, in CombatDealtIn reduction, CombatScriptParams P, out int slot, string first = null)
    {
        slot = -1;
        int k = PickWeapon(arms, foeHp, me, reduction, P, out _, first);
        if (k < 0) return int.MaxValue;
        slot = arms[k].Slot;
        var d = ArmSwing(arms[k], me, reduction);
        return d.NoDamage ? int.MaxValue : AICombatFacts.HitsToKill(foeHp > 0 ? foeHp : 1, d.PerSwingLow);
    }

    // ---- the escape decision point. STAGE 5: the yes/no question Q2 goes here (its default when unanswered is "leave");
    // with no question a fight the rules do not end goes on.
    public static CombatCall Escape(in CombatEscapeFacts f, CombatScriptParams P) => EscapeRule(f, P);

    // ---- the yes/no record of the two points (S/AICombatRules.cs writes it; pure here so CSF checks it — 검수 S5)
    // engage (one line per fight, its own key): the answer is what was DONE — taken (yes) or not (no); a held-back leave is
    // "taken" with ruleAnswer leave / heldBack true in the facts.
    public static bool EngageAnswer(bool acts, bool noMelee) => !acts && !noMelee;
    // escape: the answer is what the RULE decided — leave = yes, stay = no; whether it acted (or was held back by
    // InterimReleaseOn) is in the facts (acted / heldBack). Written when the rule's answer changes (stay ↔ leave) or a leave
    // acts. A held-back leave and a stay thus differ in the answer, so the common caller's guard against the same answer
    // within 30 s cannot drop the held-back leave after a stay (검수 S1). said: -1 none, 0 stay, 1 leave.
    // Records escape rule changes: stay <-> leave, acting leave, or stay -> stay with a different rule name.
    public static bool RetreatRecord(ref int said, string lastWord, in CombatCall call, bool acts, out bool answer)
    {
        answer = call.Decided && !call.Fight;
        if (!call.Decided) return false;
        int s = call.Fight ? 0 : 1;
        string prevRule = RuleNameOf(lastWord);
        string curRule = call.Rule ?? "";
        bool stayChanged = call.Fight && !string.IsNullOrEmpty(prevRule) && !string.Equals(prevRule, curRule, StringComparison.Ordinal);
        bool write = s != said || (!call.Fight && acts) || stayChanged;
        said = s;
        return write;
    }
    private static string RuleNameOf(string word)
    {
        if (string.IsNullOrEmpty(word)) return "";
        int colon = word.IndexOf(':');
        return colon >= 0 ? word.Substring(0, colon) : word;
    }
    public static string RecordKey(string q, int heldId, int fightN) => $"{q}:e{heldId}:{fightN}";

    public static string EngageRecordKey(int heldId, int fightN, int seq)
        => seq <= 0 ? RecordKey("engage", heldId, fightN) : RecordKey("engage", heldId, fightN) + "#" + seq;

    public static string EngageOutcomeKey(string engageNoteKey, int heldId, int fightN)
        => !string.IsNullOrEmpty(engageNoteKey) ? engageNoteKey : RecordKey("engage", heldId, fightN);

    // Initializes stretch-scoped engage state and returns the record key for this engage stretch.
    public static string BeginEngageStretch(CombatScriptState st, float now, int hp, int hitsNow, string engageRule, string leaveRule = "")
    {
        st.EngageRule = engageRule ?? "";
        st.HpAtFight = hp;
        st.EngageAt = now;
        st.EngageHits0 = hitsNow;
        st.EngageKilledAt = -1f;
        st.EngageRetreatRule = "";
        st.EngageLeaveRule = leaveRule ?? "";
        st.EngageNoted = true;
        st.EngageNoteKey = EngageRecordKey(st.HeldId, st.FightN, st.EngageSeq);
        return st.EngageNoteKey;
    }

    // Closes the active engage stretch and builds its stretch-scoped outcome JSON without clearing fight-wide rules.
    public static bool CloseEngageStretch(CombatScriptState st, bool closingPrior, bool taken, float fightKilledAt, float fightAt, int hpNow, int hitsNow, bool downed, bool fled, bool escaped, bool released, string releaseWhy, out string key, out string outcomeJson)
    {
        key = "";
        outcomeJson = "";
        if (st == null || !st.EngageNoted) return false;
        st.EngageNoted = false;
        key = EngageOutcomeKey(st.EngageNoteKey, st.HeldId, st.FightN);
        st.EngageNoteKey = "";
        int endHp;
        int stretchHits;
        float stretchKilledAt;
        float stretchStart;
        if (closingPrior)
        {
            endHp = st.EscapeHp >= 0 ? st.EscapeHp : hpNow;
            int endHitsRaw = st.EscapeHits >= 0 ? st.EscapeHits : hitsNow;
            stretchHits = Math.Max(0, endHitsRaw - st.EngageHits0);
            stretchKilledAt = st.EngageKilledAt;
            stretchStart = st.EngageSeq == 0 && fightAt >= 0f ? fightAt : st.EngageAt;
            st.EngageSeq++;
            st.RetreatSaid = -1;
        }
        else
        {
            endHp = hpNow;
            stretchHits = st.EngageSeq == 0 ? hitsNow : Math.Max(0, hitsNow - st.EngageHits0);
            stretchKilledAt = st.EngageKilledAt >= 0f
                ? st.EngageKilledAt
                : (st.EngageSeq == 0 ? fightKilledAt : (fightKilledAt >= 0f && st.EngageAt >= 0f && fightKilledAt >= st.EngageAt ? fightKilledAt : -1f));
            stretchStart = st.EngageSeq == 0 && fightAt >= 0f ? fightAt : (st.EngageAt >= 0f ? st.EngageAt : fightAt);
        }
        float secs = stretchKilledAt >= 0f && stretchStart >= 0f ? Math.Max(0f, stretchKilledAt - stretchStart) : -1f;
        outcomeJson = AICombatFacts.OutcomeJson(taken, stretchKilledAt >= 0f, secs, st.HpAtFight, endHp, stretchHits, downed, released, releaseWhy, st.EngageRule, st.EngageRetreatRule, st.EngageLeaveRule, fled, escaped);
        return true;
    }

    // Determines whether a taken fight ended by hand-back/escape/emergency-stop and supplies the release reason.
    public static bool OutcomeReleased(bool taken, bool stReleased, string stReleaseWhy, bool endedByEscape, bool escaped, string escapeWhy, bool emergencyStopped, string emergencyWhy, out string why)
    {
        if (!taken) { why = ""; return false; }
        if (stReleased) { why = stReleaseWhy ?? ""; return true; }
        if (escaped || endedByEscape)
        {
            why = !string.IsNullOrEmpty(escapeWhy) ? escapeWhy : (escaped ? "escaped" : "released");
            return true;
        }
        if (emergencyStopped)
        {
            why = !string.IsNullOrEmpty(emergencyWhy) ? emergencyWhy : "emergency-stop";
            return true;
        }
        why = "";
        return false;
    }
    // 2b 실기 낮-2 (2026-11-15): the round line's leaveRule — the last leave of this fight that ACTED (the engage's or the
    // escape rows': the body ran away or let the fight go), "<rule>:leave". A later stay (no-threat, cannot-flee after a
    // flight that could not be made) does not clear it — retreatRule keeps its meaning (the last escape row decided).
    public static string LeaveRuleAfter(string leaveRule, in CombatCall call, bool acts)
        => call.Decided && !call.Fight && acts && call.Rule != "" ? call.Rule + ":leave" : leaveRule ?? "";

    // 2a-2 검수 M1, 2b: an item that lets the decision model fight when the script has no melee weapon — an unbroken ranged
    // weapon / tome (every *Weapon type but MeleeWeapon: range, summoning, throwing, beam). 2b (HEAD): a damaging tool is a
    // melee candidate now (MeleeArm), so it is no longer an "other arm".
    public static bool OtherArm(string objectType, bool broken) => AIHandCapabilities.IsDistanceWeapon(objectType) && !broken;
    // 2b (HEAD): a damaging tool — MiningPick, Sledge, DrillTool, Shovel, Hoe
    public static bool DamagingTool(string objectType) => AIHandCapabilities.IsMiningTool(objectType) || objectType == "Shovel" || objectType == "Hoe";
    // 2b (HEAD): a melee candidate of the fighting body — an unbroken melee weapon or an unbroken pickaxe / sledgehammer (a
    // broken tool is no candidate, as a broken weapon is not). 검수 반영 (HEAD b): until a live run shows their primary only
    // swings, the shovel, the hoe and the drill are NOT candidates (their primary may dig / till / drill) — a later check.
    public static bool ToolCandidate(string objectType) => objectType == "MiningPick" || objectType == "Sledge";
    public static bool MeleeArm(string objectType, bool broken) => !broken && (objectType == "MeleeWeapon" || ToolCandidate(objectType));

    // ---- 검수 S4 / S5: the hotbar slot a bag item goes into (S/AICombatArms.ToHotbar moves it by SLOT, not by ObjectID).
    //   prefer (a hotbar slot, not a kept one: a broken weapon's slot) → the first empty hotbar slot (not kept) → the last
    //   slot (9 → 0) that is not kept, not the held one and holds neither a weapon / tool nor gear → (S5) the last such slot
    //   whose weapon / tool is BROKEN (so a hotbar full of broken things never makes the body run with a good weapon in the
    //   bag). keep / keep2: the body's weapon slot and a food just moved for an eat. -1: no room.
    public static int HotbarRoom(IReadOnlyList<CombatSlotItem> hotbar, int keep, int keep2, int held, int prefer)
    {
        if (hotbar == null) return -1;
        int n = Math.Min(10, hotbar.Count);
        bool kept(int i) => i == keep || i == keep2 || hotbar[i].Pinned;
        if (prefer >= 0 && prefer < n && !kept(prefer)) return prefer;
        for (int i = 0; i < n; i++) if (hotbar[i].Empty && !kept(i)) return i;
        for (int i = n - 1; i >= 0; i--) if (!kept(i) && i != held && !hotbar[i].Empty && !hotbar[i].Arm && !hotbar[i].Gear) return i;
        for (int i = n - 1; i >= 0; i--) if (!kept(i) && i != held && !hotbar[i].Empty && hotbar[i].Arm && hotbar[i].Broken && !hotbar[i].Gear) return i;
        return -1;
    }

    // Temporary eating exhausts unpinned equipment before borrowing a protected slot.
    public static int HotbarTempEatRoom(IReadOnlyList<CombatSlotItem> hotbar, int keep, int keep2, int held)
    {
        if (hotbar == null) return -1;
        int best = -1, rank = int.MaxValue;
        for (int i = Math.Min(10, hotbar.Count) - 1; i >= 0; i--)
        {
            var it = hotbar[i];
            if (i == keep || i == keep2 || i == held || it.Empty) continue;
            int r = it.Gear ? 1 : it.Weapon ? 3 : it.Arm ? 2 : 0;
            if (!it.Pinned && r == 0) continue;
            if (it.Pinned) r += 4;
            if (r < rank) { best = i; rank = r; }
        }
        return best;
    }

    // Verifies the displaced item is still intact in the bag slot and the hotbar slot holds either the eaten food or is empty.
    public static bool TempEatRestoreOk(in InventoryStamp curBag, in InventoryStamp expectedDisplaced, in InventoryStamp curHot, int foodId, int foodVar, out string why)
    {
        if (expectedDisplaced.Id == 0 || !curBag.Exact(expectedDisplaced)) { why = "bag-mismatch"; return false; }
        if (curHot.Id != 0 && (curHot.Id != foodId || curHot.Variation != foodVar)) { why = "hot-mismatch"; return false; }
        why = "ok";
        return true;
    }

    public static bool TempToolRestoreOk(in InventoryStamp curBag, in InventoryStamp expectedDisplaced,
        in InventoryStamp curHot, int toolId, int toolVar, bool hotIsSameToolType, out string why)
    {
        if (expectedDisplaced.Id == 0)
        {
            if (curBag.Id != 0) { why = "bag-occupied"; return false; }
        }
        else if (!curBag.Exact(expectedDisplaced)) { why = "bag-mismatch"; return false; }
        if (toolId == 0 || curHot.Id == 0 || (!hotIsSameToolType && (curHot.Id != toolId || curHot.Variation != toolVar)))
        {
            why = "hot-mismatch";
            return false;
        }
        why = "ok";
        return true;
    }

    // ---- 2b 실기 중-2 (2026-11-15): the GAME swapped the held weapon. When the held one breaks, the game itself
    // (ChangeDurabilitySystem → InventoryUtility.TryReplaceBrokenObject) swaps the first unbroken item of the same ObjectType
    // from anywhere carried (slot 0 on) into the broken one's slot, so that slot still holds a candidate and WeaponCheck saw
    // nothing (no why=broken, no swap counted, the old weapon's seen swings kept). The slot's last look against this frame's:
    // another item (id / variation), or the same one with MORE durability (wear only lowers it) → true. An empty memory or an
    // empty slot is no replacement (the bag / gone paths have those). ids: the ObjectID as int, 0 none; dur: the amount.
    public static bool HeldReplaced(int prevId, int prevVar, int prevDur, int curId, int curVar, int curDur)
    {
        if (prevId == 0 || curId == 0) return false;
        if (prevId != curId || prevVar != curVar) return true;
        return curDur > prevDur;
    }

    // ---- 검수 낮-6 · 낮-1 (2026-11-16): KeepWeapon's memory and its compare as values (S/AICombatScriptSkill.Kit.cs runs these).
    // CombatArmSeen: the weapon slot's item at the last look — slot (-1 none), fight, id / variation / durability, and Broken:
    // how many broken items of that id are elsewhere (hotbar and bag), counted only while the durability is ArmBreakWatch or
    // less (the weapon may break on the next swing; -1 not counted); Spare (검수 새-1): how many unbroken items of that id are
    // elsewhere, counted with Broken (-1 when Broken is).
    public const int ArmBreakWatch = 20;
    public struct CombatArmSeen { public int Slot, Fight, Id, Var, Dur, Broken, Spare; }
    public static CombatArmSeen ArmNone => new CombatArmSeen { Slot = -1, Fight = -1, Broken = -1, Spare = -1 };
    public static bool ArmCountBroken(int id, int dur) => id != 0 && dur <= ArmBreakWatch;
    // the game swapped the held weapon since the last look: the same slot of the same fight holds another item or more
    // durability (HeldReplaced); 낮-1: or the same id with no more durability (a worn spare, 2 → 2) while a broken one of that
    // id appeared elsewhere since (broken: this frame's count, -1 not counted); 검수 새-1 (2026-11-16): and an unbroken one of
    // that id went from elsewhere since (spare: this frame's count) — the game's swap puts the broken one where the spare was,
    // so a broken one picked up into an empty slot while the held one stays (12 → 12) or only wears is no replacement.
    // Durability cannot tell the two apart: past HeldReplaced the seen durability is always this frame's or more.
    public static bool ArmReplaced(in CombatArmSeen seen, int slot, int fight, bool isArm, int id, int var, int dur, int broken, int spare)
    {
        if (!isArm || slot < 0 || slot != seen.Slot || fight != seen.Fight) return false;
        if (HeldReplaced(seen.Id, seen.Var, seen.Dur, id, var, dur)) return true;
        return id != 0 && id == seen.Id && var == seen.Var && seen.Broken >= 0 && broken > seen.Broken && seen.Spare >= 0 && spare >= 0 && spare < seen.Spare;
    }
    // the memory after a look (the script's own moves done): this frame's item, or — while an eat runs — the one before (the
    // look after the eat compares against it)
    public static CombatArmSeen ArmRemember(in CombatArmSeen was, bool eating, in CombatArmSeen now) => eating ? was : now;

    // ---- 검수 S4 / S3: whether the body looks at its weapon again this frame, and why (S/AICombatScriptSkill.Kit.cs
    // KeepWeapon): "bag" the pick is still in the bag · "broken" / "gone" the held slot no longer holds a candidate · "none"
    // no weapon · "target" the target changed · null nothing. due: RuleSeconds since the last look (a look that found no
    // spare is not repeated every frame). eating (S3): while an eat runs nothing is looked at — a move could push the food
    // just put into the hotbar out again; the look waits for the eat's end.
    // 2b 실기 중-2 (2026-11-15): "replaced" the game swapped the held weapon (HeldReplaced) — at once, not after RuleSeconds
    // (the swap is seen on one frame only), and still nothing while an eat runs.
    public static string WeaponCheck(int slot, bool slotIsArm, bool slotBroken, bool targetChanged, bool due, bool eating, bool replaced = false)
    {
        if (eating) return null;
        if (slot >= 10) return "bag";
        if (slot >= 0 && !slotIsArm) return due ? (slotBroken ? "broken" : "gone") : null;
        if (replaced && slot >= 0) return "replaced";
        if (!due) return null;
        if (slot < 0) return "none";
        return targetChanged ? "target" : null;
    }

    // ---- 2b 실기 낮-1 (2026-11-15): an eat about to start on a heal buff read from the cache (younger than BuffReadSeconds,
    // not of this frame) reads it again — a condition put on in the last half second (the test command's NewConditionsBuffer,
    // a food the decision model just ate) may not have been running at the cached read (2b 실기 eb2: buffLeft=0.0 on the
    // frame the buff was put on). Only for an eat (a wait or a no does nothing yet): one extra read per eat at most.
    // buffAge: seconds since this member's running conditions were read (< 0 none, 0 this frame).
    public static bool EatReadBuffAgain(in CombatEatCall c, float buffAge, CombatScriptParams P) => c.Eat && buffAge > 0f && buffAge < P.BuffReadSeconds;
    // 검수 낮-9 (2026-11-16): the game puts an eaten food's conditions on at its next conditions pass (NewConditionsBuffer), so the
    // frame of an eat (the decision model's, or this script's own) reads no buff even read again: an eat is held while any food
    // was eaten less than BuffReadSeconds ago (ateAgo: seconds since the last eat, < 0 none) — the rows look again then
    public static bool EatJustAte(float ateAgo, CombatScriptParams P) => ateAgo >= 0f && ateAgo < P.BuffReadSeconds;

    // Instant healing potions only wait for a recent instant potion settle window; regular foods/HoTs wait for any recent eat.
    public static bool EatJustAteFor(bool isInstantPotion, float lastAnyAgo, float lastInstantPotionAgo, CombatScriptParams P)
        => isInstantPotion ? EatJustAte(lastInstantPotionAgo, P) : EatJustAte(lastAnyAgo, P);

    // ---- 2b 실기 낮-4 (2026-11-15): this frame's health drop as a hit (S/AICombatSense.Read: HurtNow, Drop → the hook's
    // hitValues, OneHitSeen, the measure's hit lines). 0 — no hit — when the health did not drop; when AIVitals' reading says
    // it is a lower max (vitalsLost ≤ 0: hunger, its max of the last tick); when the drop only follows the max with conditions
    // of THIS frame (maxNow: a max health buff that ended, LarvaMeat 174 → 166 — AIVitals' max was still the old one; ≤ 0 not
    // read); when the test command 'hp' set exactly this value at most TestHpFrames frames ago (testHpAge ≥ 0; 2b 실기 e4
    // hitValues=[8,66]: 66 was 'hp 100'). Else the hit's own part (the part above the new max is not the hit's).
    // 검수 중-B (2026-11-16): prevMax — the max with conditions of the LAST read (≤ 0 not known). When it changed since, the game
    // scaled the health with it (MaxScaledHp) before any hit of the frame: only what is below that is the hit's — a buff
    // that ended with the health not full (120/174 → 114/166) is no hit; the old rule (the part above the new max only) took 6.
    public const int TestHpFrames = 3;
    public static int HitDrop(int prevHp, int hp, int maxNow, int vitalsLost, int testHpTo, int testHpAge, int prevMax = 0)
    {
        if (prevHp <= 0 || hp >= prevHp || vitalsLost <= 0) return 0;
        if (testHpTo >= 0 && testHpAge >= 0 && testHpAge <= TestHpFrames && hp == testHpTo) return 0;
        if (prevMax > 0 && maxNow > 0 && maxNow != prevMax) return Math.Max(0, MaxScaledHp(prevHp, prevMax, maxNow) - hp);
        return AIBaseGuard.HurtAmount(prevHp, hp, maxNow > 0 ? maxNow : int.MaxValue);
    }
    // 검수 낮-5 (2026-11-16): the test command's mark as the sense reads it (S/AICombatSense.Read) — the FIRST read after the
    // command is the command's own (age 0 for HitDrop), however many frames later: nothing reads the sense while held, so
    // 'hp 80' → 'wait 2' → 'hold off' had its first read 120 frames on (past TestHpFrames: the drop to 80 was a hit). The mark is
    // gone after that read. No mark: -1 (to = -1).
    public static int TestHpFirstRead(ref int testHpTo, ref int testHpFrame, out int to)
    {
        to = testHpTo;
        if (testHpFrame < 0) { to = -1; return -1; }
        testHpTo = -1; testHpFrame = -1;
        return 0;
    }
    // 검수 중-B: the game's own scaling when the max health with conditions changes (decompiled
    // Pug.Other/UpdateHealthByMaxHealthSystem.Execute: num = (float)max / (float)previousMaxHealth;
    // health = math.clamp((int)math.round((float)health * num), 0, max) — math.round is System.Math.Round, to even; players
    // have MaxHealthChangeAffectHealthCD, StartGameRPCSystem). Float steps as the game's.
    public static int MaxScaledHp(int hp, int prevMax, int max)
    {
        if (prevMax <= 0) return Math.Min(hp, max);
        float num = (float)max / (float)prevMax;
        int r = (int)(float)Math.Round((float)hp * num);
        return r < 0 ? 0 : r > max ? max : r;
    }

    // ---- 검수 S4: one frame of an eat with the food asked into the hand: eaten (the count dropped), given up (not eaten
    // within EatGiveUpSeconds), else hold on (the secondary is held from the frame the food is in the hand).
    public static CombatEatStep EatProgress(bool countDropped, float sinceAsk, CombatScriptParams P)
        => countDropped ? CombatEatStep.Eaten : sinceAsk > P.EatGiveUpSeconds ? CombatEatStep.GiveUp : CombatEatStep.Hold;

    // ---- 검수 S1: a start of the attack cooldown timer counts as MY swing only when the hand held the body's weapon that
    // frame and no eat ran (an eat may start the same timer — design 2.5's guess)
    public static bool CountsAsSwing(int heldSlot, int weaponSlot, bool eating) => !eating && weaponSlot >= 0 && heldSlot == weaponSlot;

    // whether a leave acts now (a fight call always "acts": nothing changes)
    public static bool Acts(in CombatCall c, CombatScriptParams P) => c.Decided && !c.Fight && (!c.Health || P.InterimReleaseOn);

    // ---- 2b, design 2.5: the weapon. Of the candidates (MeleeArm items of the hotbar AND the bag) the one with the shortest
    // expected time to kill the target: hitsToKill at the spread's LOW end of a swing (the same count as the rules — 검수 S4)
    // × that item's swing seconds. A swing is reckoned as the rules do (AICombatFacts.PerSwing: seen on this target — the held
    // weapon only — → this weapon's seen mean → its base damage × my % through the target's reduction). A candidate that
    // deals nothing by the reckoning is not picked while another is there; one whose damage cannot be reckoned (no base,
    // nothing seen) comes after every reckoned one. Ties: the weapon held now (no swap for nothing), a melee weapon before a
    // tool, the hotbar before the bag, the larger swing, the lower slot. -1: no candidate.
    // first: the item picked before the rest (the worn gear set's weapon); none of it, or it deals nothing here: the rest as ever.
    public static int PickWeapon(IReadOnlyList<CombatArm> arms, int foeHp, in CombatMyEffects me, in CombatDealtIn reduction, CombatScriptParams P, out string why, string first = null)
    {
        if (!string.IsNullOrEmpty(first))
        {
            int k = PickAmong(arms, foeHp, me, reduction, P, out why, first);
            if (k >= 0 && !ArmSwing(arms[k], me, reduction).NoDamage) return k;
        }
        return PickAmong(arms, foeHp, me, reduction, P, out why, null);
    }
    static int PickAmong(IReadOnlyList<CombatArm> arms, int foeHp, in CombatMyEffects me, in CombatDealtIn reduction, CombatScriptParams P, out string why, string only)
    {
        why = "후보 없음";
        if (arms == null || arms.Count == 0) return -1;
        int hp = foeHp > 0 ? foeHp : 1000;   // the target's health not read: the ranking is the same (damage per second)
        int best = -1; float bestSec = 0f; int bestRank = 0; CombatDealt bestD = default;
        for (int k = 0; k < arms.Count; k++)
        {
            var a = arms[k];
            if (!MeleeArm(a.Type, a.Broken) || only != null && a.Id != only) continue;
            var d = ArmSwing(a, me, reduction);
            int hits = d.NoDamage ? int.MaxValue : AICombatFacts.HitsToKill(hp, d.PerSwingLow);
            float sec = hits == int.MaxValue ? float.PositiveInfinity : hits * (a.SwingSeconds > 0f ? a.SwingSeconds : P.SwingSeconds);
            int rank = d.NoDamage ? 2 : hits == int.MaxValue ? 1 : 0;   // reckoned < not reckoned < no damage
            bool better;
            if (best < 0) better = true;
            else if (rank != bestRank) better = rank < bestRank;
            else if (rank == 0 && Math.Abs(sec - bestSec) > 1e-4f) better = sec < bestSec;
            else better = Before(a, arms[best], d, bestD);
            if (better) { best = k; bestSec = sec; bestRank = rank; bestD = d; }
        }
        if (best < 0) return -1;
        var b = arms[best];
        string n(float s) => float.IsInfinity(s) ? "?" : s.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        why = bestRank == 2 ? "모든 후보가 셈상 피해 없음" : bestRank == 1 ? $"피해를 셀 수 없음({b.Id})" : $"예상 처치 {n(bestSec)}초(한 타 {bestD.PerSwingLow}~{bestD.PerSwing}, {bestD.Src})";
        return best;
    }
    // a swing of one candidate, reckoned as the rules do (only the held weapon has this fight's seen swings)
    public static CombatDealt ArmSwing(in CombatArm a, in CombatMyEffects me, in CombatDealtIn reduction)
        => AICombatFacts.PerSwing(new CombatDealtIn { SeenSum = a.Current ? a.SeenSum : 0, SeenN = a.Current ? a.SeenN : 0, HasStats = a.HasStats, StatsPerHit = a.StatsPerHit, WeaponBase = a.Broken ? 0 : a.Base, Me = me, HasReduction = reduction.HasReduction, Reduction = reduction.Reduction, MaxPerHit = reduction.MaxPerHit, MinPerHit = reduction.MinPerHit, CapWindow = reduction.CapWindow });
    static bool Before(in CombatArm a, in CombatArm b, in CombatDealt da, in CombatDealt db)
    {
        if (a.Current != b.Current) return a.Current;
        bool wa = a.Type == "MeleeWeapon", wb = b.Type == "MeleeWeapon";
        if (wa != wb) return wa;
        bool ha = a.Slot < 10, hb = b.Slot < 10;
        if (ha != hb) return ha;
        if (da.PerSwing != db.PerSwing) return da.PerSwing > db.PerSwing;
        return a.Slot < b.Slot;
    }
    // the candidates for a line: "slot0:IronSword(MeleeWeapon) 2.4s | slot12:CopperMiningPick(MiningPick) ?"
    public static string ArmsText(IReadOnlyList<CombatArm> arms, int foeHp, in CombatMyEffects me, in CombatDealtIn reduction, CombatScriptParams P)
    {
        if (arms == null || arms.Count == 0) return "-";
        var parts = new List<string>();
        int hp = foeHp > 0 ? foeHp : 1000;
        foreach (var a in arms)
        {
            string s = $"slot{a.Slot}:{a.Id}({a.Type}{(a.Broken ? ",broken" : "")})";
            if (MeleeArm(a.Type, a.Broken))
            {
                var d = ArmSwing(a, me, reduction);
                int hits = d.NoDamage ? int.MaxValue : AICombatFacts.HitsToKill(hp, d.PerSwingLow);
                s += d.NoDamage ? " no-damage" : hits == int.MaxValue ? " ?" : " " + (hits * (a.SwingSeconds > 0f ? a.SwingSeconds : P.SwingSeconds)).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + "s/" + hits + "x" + d.PerSwingLow + "(" + d.Src + ")";
            }
            else s += " -";
            parts.Add(s);
        }
        return string.Join(" | ", parts);
    }

    // ---- 2b (the user, 2026-11-14: "음식 회복량을 계산해서 음식 낭비 없는 체력에선 무조건 먹게 해"), replacing design 3.1's
    // 30 % / 80 % rows. In this order:
    //   no healing food → no · no food on hand fits the missing health without waste (missing + EatWasteAllowed < its full
    //   heal) → no · the chosen food's heal condition runs with more than EatBuffSeconds left → no (design 2.5, the user) ·
    //   else EAT: no threat attached (the nearest threat farther than EatNearTiles, or a wall between) → now; attached → in a
    //   safe gap (EatGap) and wait for one meanwhile.
    // 'The target has one swing left → no' (design 3.1) is gone: the user said always (무조건). No 'no rule' band is left, so
    // the stage 5 Q3 has no place here any more. An eat is not a leave: InterimReleaseOn does not hold it back.
    public static CombatEatCall EatRule(in CombatEatFacts f, CombatScriptParams P)
    {
        if (!f.HasFood) return EatNo("no-food", "회복 음식 없음");
        string missText = f.DotNow > 0 ? $"잃은 체력 {f.Missing}(+화상 {f.DotNow}={f.Missing + f.DotNow})" : $"잃은 체력 {f.Missing}";
        if (f.FoodHeal <= 0) return string.IsNullOrEmpty(f.PotionWhy) ? EatNo("waste", $"{missText} < 가장 작은 음식 회복 {f.SmallestHeal}(먹으면 남음)")
            : EatNo("potion-save", $"맞는 음식 없음, {f.PotionWhy}");
        if (f.BuffLeft > P.EatBuffSeconds) return EatNo("buff", $"회복 버프가 {f.BuffLeft:F1}초 남음(> {P.EatBuffSeconds:F0}초)");
        string fit = $"{missText} ≥ 음식 회복 {f.FoodHeal}(낭비 없음){(string.IsNullOrEmpty(f.PotionWhy) ? "" : ", " + f.PotionWhy)}";
        if (f.FoodMed && !f.FoodHot)
            return new CombatEatCall { Decided = true, Eat = true, Rule = "no-waste-potion", Why = fit + ", 즉시 치유 물약 즉시 복용" };
        if (f.ChargeDanger) return new CombatEatCall { Decided = true, Eat = false, Wait = true, Rule = "no-waste-wait", Why = fit + ", 돌진 위험 대기(" + (string.IsNullOrEmpty(f.ChargeDangerWhy) ? "돌진 중" : f.ChargeDangerWhy) + ")" };
        if (!f.Attached) return new CombatEatCall { Decided = true, Eat = true, Rule = "no-waste", Why = fit + ", 붙은 위협 없음" };
        if (f.Gap) return new CombatEatCall { Decided = true, Eat = true, Rule = "no-waste-gap", Why = fit + ", 틈(" + f.GapWhy + ")" };
        return new CombatEatCall { Decided = true, Eat = false, Wait = true, Rule = "no-waste-wait", Why = fit + ", 틈을 기다림(" + f.GapWhy + ")" };
    }
    static CombatEatCall EatNo(string rule, string why) => new CombatEatCall { Decided = true, Eat = false, Rule = rule, Why = why };

    // ---- 2b (the user): a food's FULL heal, by the game's own rules (extraction 아이템-사용 item-eat, 피해-계산 R20):
    //   HealthAddition v            → v at once
    //   HealthAdditionPercentage v  → round(max health × v / 100) at once
    //   HealOverTime v, d s         → per tick v / 10 × (1 + IncreasedHealthRegenEffectiveness / 100), fractions carried;
    //                                 ticks = floor(d) + extraTicks = floor(v / 10 × mult × ticks)   (LarvaMeat 28 / 20 s, 21 → 58)
    //   HealOverTimePercentage v, d → per tick max × v / 1000 × mult; floor(max × v / 1000 × mult × ticks)
    // 재확인 S8: the game heals once when its 1 s timer is not running and then every second (HealFromConditionsSystem.cs:170-176),
    // so a 20 s condition heals 20 or 21 times; under the no-waste rule the larger (extraTicks = CombatScriptParams.
    // EatHotExtraTicks, 1) is counted until the live 'eat after' / 20 s health shows otherwise.
    // 재확인 M3: the multiplier is SummarizedConditionsBuffer[ConditionID 105 = IncreasedHealthRegenEffectiveness] (:173).
    // Not counted: the healing potions' extra heal over time from HealingPotionAddHealOverTime (a gear effect; 0 without it),
    // poison's × 0.25 (the heal is smaller then: still no waste).
    public static int FoodHeal(IReadOnlyList<(string id, int value, float duration)> conds, int maxHp, float effectivenessPct = 0f, int extraTicks = 1, bool poisoned = false)
    {
        if (conds == null) return 0;
        double hotMult = Math.Max(0.0, (1.0 + effectivenessPct / 100.0) * (poisoned ? 0.25 : 1.0));
        double total = 0;
        foreach (var c in conds)
        {
            if (c.value <= 0) continue;
            switch (c.id)
            {
                case "HealthAddition":
                {
                    double v = c.value;
                    total += poisoned ? Math.Max(1.0, Math.Round(v * 0.25, MidpointRounding.ToEven)) : v;
                    break;
                }
                case "HealthAdditionPercentage":
                {
                    double v = Math.Round(maxHp * c.value / 100.0, MidpointRounding.ToEven);
                    total += poisoned ? Math.Max(1.0, Math.Round(v * 0.25, MidpointRounding.ToEven)) : v;
                    break;
                }
                case "HealOverTime":
                    total += Math.Floor(c.value / 10.0 * hotMult * Ticks(c.duration, extraTicks) + 1e-9);
                    break;
                case "HealOverTimePercentage":
                    total += Math.Floor(maxHp * c.value / 1000.0 * hotMult * Ticks(c.duration, extraTicks) + 1e-9);
                    break;
            }
        }
        return (int)Math.Min(int.MaxValue, total);
    }

    static double Ticks(float duration, int extra) => duration > 0f ? Math.Floor(duration) + Math.Max(0, extra) : 0;

    // ---- 재확인 S7: a COOKED food's consumed conditions as the game makes them (ConditionUIExtensions.GetConditionsOnConsume,
    // EatableSlotConsumeResultEvaluationSystem.cs:255-274): the conditionDataWhenCooked of the dish and of its two ingredients
    // (the variation encodes them), each value round(v × rarity × both) — rarity of the dish Rare 1.25 / Epic 1.5 / else 1,
    // both = 1.15 when both ingredients are 'primary' (golden plants, StarlightNautilus) — except a permanent condition
    // (kept as it is); the same condition id keeps the larger value (IncreasedMaxHealthPermanent adds up); then every
    // duration × (1 + LongerCookedFoodBuffs / 100). The hunger value's player bonus is left out (it heals nothing).
    // permanent(id): the conditions table's isPermanent (S/AICombatArms.cs reads it).
    public static List<(string id, int value, float duration)> CookedConditions(IReadOnlyList<IReadOnlyList<(string id, int value, float duration)>> sources, float rarityMult, bool bothPrimary, float longerPct, Func<string, bool> permanent)
    {
        var order = new List<string>(); var map = new Dictionary<string, (int value, float duration)>();
        float both = bothPrimary ? 1.15f : 1f;
        if (sources != null)
            foreach (var src in sources)
            {
                if (src == null) continue;
                foreach (var c in src)
                {
                    if (string.IsNullOrEmpty(c.id) || c.id == "None") continue;
                    int v = permanent != null && permanent(c.id) ? c.value : (int)Math.Round(c.value * (double)(rarityMult * both), MidpointRounding.ToEven);
                    if (!map.TryGetValue(c.id, out var had)) { map[c.id] = (v, c.duration); order.Add(c.id); }
                    else if (c.id == "IncreasedMaxHealthPermanent") map[c.id] = (had.value + v, c.duration);
                    else if (had.value < v) map[c.id] = (v, c.duration);
                }
            }
        var res = new List<(string, int, float)>();
        foreach (var id in order) { var x = map[id]; res.Add((id, x.value, x.duration * (1f + longerPct / 100f))); }
        return res;
    }

    // ---- 2b (the user): of the foods on hand, the one that fits best without waste — the LARGEST full heal that is still
    // ≤ the missing health + EatWasteAllowed; -1 when none fits (then no eat). Ties: the hotbar first, the lower slot.
    public static int PickFood(IReadOnlyList<CombatFood> foods, int missing, CombatScriptParams P)
    {
        int best = -1;
        if (foods == null) return -1;
        for (int k = 0; k < foods.Count; k++)
        {
            var f = foods[k];
            if (f.Heal <= 0 || f.Heal > missing + P.EatWasteAllowed) continue;
            if (best < 0 || f.Heal > foods[best].Heal || f.Heal == foods[best].Heal && f.Slot < foods[best].Slot) best = k;
        }
        return best;
    }

    // ---- 전투 물약 (2026-11-25, the user: "음식 먼저, 물약은 아껴 씀 — 회복량이 클수록 더 낮은 체력까지 아낌"; 재검수 뒤 결정:
    // "천천히 회복되는 종류랑 별개로 회복 물약은 기준 체력에서 바로 사용하게 해"): the eat's pick with the potions kept. A potion
    // that heals h has its line: health ≤ PotionAfterHpShare × max − h (after drinking it the health is at most PotionAfterHpShare
    // of max — 0.8: a 30 % potion at 50 %, a 40 % potion at 40 %; any other heal by the same line).
    //   at or under a potion's line (and it fits the missing health): the potion at once, whatever food is on hand — a food's heal
    //   over time, or a food the running heal over time would block ('buff'), does not change it; of several, PickFood (the
    //   largest that fits);
    //   over every line: no potion — the food by the no-waste rule (PickFood) as before, the kept potion said.
    // 재검수 2 P1: under the line an instant potion goes before a drink that heals over time (HeartberrySoda, DistilledSlime —
    // potions by N2), as the user said ("천천히 회복되는 종류랑 별개로 물약은 바로"); a drink that heals over time is no
    // candidate while a heal over time runs on me with more than EatBuffSeconds left (hotLeft, read only then: the eat rows
    // would refuse it — 'buff' — and by game rule R18 it would be ignored or replace the running one).
    // why: the words for the record ("": no potion on hand fits the missing health).
    public static int PotionLine(int heal, int maxHp, CombatScriptParams P) => AICombatRetreatPolicy.PotionLineFor(heal, maxHp, P);
    public static int PickFoodOrPotion(IReadOnlyList<CombatFood> foods, int hp, int maxHp, int missing, CombatScriptParams P, out string why, Func<float> hotLeft = null, int oneHit = 0, int dotPending = 0)
    {
        why = "";
        if (foods == null || foods.Count == 0) return -1;
        if (P == null) P = CombatScriptParams.Default;
        int dot = Math.Max(0, dotPending);
        int effMissing = missing;
        if (dot > 0 && maxHp > 0 && (hp <= dot || (missing > 0 && hp - dot <= maxHp * P.EatHpStart)))
            effMissing = Math.Min(Math.Max(0, maxHp - 1), missing + dot);
        int dangerHit = Math.Max(oneHit, dot);
        bool potionOff = P.Retreat.PotionOff;
        bool hasExplicitPotionPct = P.Retreat.PotionPct.HasValue && P.Retreat.PotionPct.Value > 0;
        if (hasExplicitPotionPct)
        {
            int pctIdx = AICombatRetreatPolicy.PickInstantPotionByPct(foods, hp, maxHp, effMissing, P.Retreat.PotionPct.Value, out int pctLine);
            if (pctIdx >= 0)
            {
                var pp = foods[pctIdx];
                why = $"물약 {pp.Id}(회복 {pp.Heal}) — 체력 {hp} ≤ 지정 선 {pctLine}({P.Retreat.PotionPct.Value}%)이라 바로 마심";
                return pctIdx;
            }
        }
        var food = new List<CombatFood>(); var pot = new List<CombatFood>(); var foodAt = new List<int>(); var potAt = new List<int>();
        var keptQuick = new List<CombatFood>(); var keptQuickAt = new List<int>();
        int keptHeal = 0, keptLine = 0;
        bool skippedInstantByOff = false;
        for (int k = 0; k < foods.Count; k++)
        {
            var f = foods[k];
            if (!f.Medicine) { food.Add(f); foodAt.Add(k); continue; }
            if (!f.HealsOverTime && potionOff)
            {
                if (f.Heal > 0) skippedInstantByOff = true;
                continue;
            }
            if (!f.HealsOverTime && hasExplicitPotionPct)
            {
                if (f.Heal > 0)
                {
                    int pctLine = PotionLine(f.Heal, maxHp, P);
                    if (f.Heal > keptHeal) { keptHeal = f.Heal; keptLine = pctLine; }
                }
                continue;
            }
            if (f.Heal <= 0 || f.Heal > effMissing + P.EatWasteAllowed) continue;   // a potion that does not fit is no question
            int line = f.HealsOverTime ? AICombatRetreatPolicy.DefaultPotionLine(f.Heal, maxHp, P) : PotionLine(f.Heal, maxHp, P);
            if (hp <= line) { pot.Add(f); potAt.Add(k); }
            else
            {
                if (f.Heal > keptHeal) { keptHeal = f.Heal; keptLine = line; }
                if (!f.HealsOverTime) { keptQuick.Add(f); keptQuickAt.Add(k); }
            }
        }
        var quick = new List<CombatFood>(); var quickAt = new List<int>(); var slow = new List<CombatFood>(); var slowAt = new List<int>();
        for (int k = 0; k < pot.Count; k++) if (pot[k].HealsOverTime) { slow.Add(pot[k]); slowAt.Add(potAt[k]); } else { quick.Add(pot[k]); quickAt.Add(potAt[k]); }
        int qi = PickFood(quick, effMissing, P);
        if (qi >= 0) { var p = quick[qi]; why = $"물약 {p.Id}(회복 {p.Heal}) — 체력 {hp} ≤ 마실 선 {PotionLine(p.Heal, maxHp, P)}이라 바로 마심"; return quickAt[qi]; }
        bool hotRead = false; float hotVal = 0f;
        float ReadHot() { if (!hotRead) { hotRead = true; hotVal = hotLeft != null ? hotLeft() : 0f; } return hotVal; }
        string slowWhy = "";
        if (slow.Count > 0)
        {
            float left = ReadHot();
            if (left <= P.EatBuffSeconds)
            {
                int si = PickFood(slow, effMissing, P);
                if (si >= 0) { var p = slow[si]; why = $"물약 {p.Id}(지속 회복 {p.Heal}) — 체력 {hp} ≤ 마실 선 {AICombatRetreatPolicy.DefaultPotionLine(p.Heal, maxHp, P)}이라 바로 마심"; return slowAt[si]; }
            }
            else slowWhy = $"지속 회복 음료는 지속 회복이 {left:F1}초 남아 못 마심";
        }
        int fi = PickFood(food, effMissing, P);
        bool blockedByHot = false;
        if (fi >= 0 && food[fi].HealsOverTime && hotLeft != null)
        {
            float left = ReadHot();
            if (left > P.EatBuffSeconds)
            {
                var instantFood = new List<CombatFood>(); var instantFoodAt = new List<int>();
                for (int k = 0; k < food.Count; k++) if (!food[k].HealsOverTime) { instantFood.Add(food[k]); instantFoodAt.Add(foodAt[k]); }
                int ifi = PickFood(instantFood, effMissing, P);
                if (ifi >= 0)
                {
                    why = keptHeal > 0 ? $"물약(회복 {keptHeal})은 아낌 — 체력 {hp}/{maxHp} > 마실 선 {keptLine}(마신 뒤 {P.PotionAfterHpShare * 100:F0}% 이하일 때)" : "";
                    if (skippedInstantByOff) why = "즉시 치유 물약은 아낌(potion_pct=0)";
                    if (slowWhy != "") why = why == "" ? slowWhy : why + "; " + slowWhy;
                    return instantFoodAt[ifi];
                }
                blockedByHot = true;
            }
        }
        bool lethalBurnSlowOnly = dot > 0 && hp <= dot && fi >= 0 && food[fi].HealsOverTime;
        if (!potionOff && (fi < 0 || blockedByHot || lethalBurnSlowOnly) && dangerHit > 0 && AICombatFacts.HitsICanTake(hp, dangerHit) <= P.OneHitDown && keptQuick.Count > 0)
        {
            var rescue = new List<CombatFood>(); var rescueAt = new List<int>();
            for (int k = 0; k < keptQuick.Count; k++)
            {
                if (AICombatFacts.HitsICanTake(hp + keptQuick[k].Heal, dangerHit) >= 2)
                {
                    rescue.Add(keptQuick[k]); rescueAt.Add(keptQuickAt[k]);
                }
            }
            int ri = PickFood(rescue, effMissing, P);
            if (ri >= 0)
            {
                var p = rescue[ri];
                why = dot > 0 && dot >= oneHit
                    ? $"위급 물약 {p.Id}(회복 {p.Heal}) — 활성 화상 치사 위기({hp}/{dot}) 즉시 구제"
                    : $"위급 물약 {p.Id}(회복 {p.Heal}) — 1방 컷 위기({hp}/{dangerHit})에서 2방 이상 확보";
                return rescueAt[ri];
            }
        }
        why = keptHeal > 0 ? $"물약(회복 {keptHeal})은 아낌 — 체력 {hp}/{maxHp} > 마실 선 {keptLine}(마신 뒤 {P.PotionAfterHpShare * 100:F0}% 이하일 때)" : "";
        if (skippedInstantByOff) why = "즉시 치유 물약은 아낌(potion_pct=0)";
        if (slowWhy != "") why = why == "" ? slowWhy : why + "; " + slowWhy;
        return fi >= 0 ? foodAt[fi] : -1;
    }

    // ---- 2b, design 2.5: a safe gap for an eat while the enemy is near — the body's own timing (AICombatBody's danger test
    // and AICombatScript.NextTellIn): no wind-up running and no hit on its way (wind-up end + VictimHitDelay + a tick), and
    // either I am outside its zone + DodgeReachPad or its next wind-up cannot start within EatGapSeconds.
    // 검수 S2: the wind-up / hit cases are the body's own (AICombatScript.TimeToHit) — an attack first read inside its attack
    // phase with the hit not done counts as a hit on its way too.
    public static bool EatGap(in CombatFoeRead r, float zone, CombatScriptParams P, out string why)
    {
        if (r.Phase == 1) { why = "전조 중"; return false; }
        var h = AICombatScript.TimeToHit(r, P);
        if (h.Case == CombatHitCase.Tell) { why = "전조 중"; return false; }
        if (h.Case == CombatHitCase.Striking) { why = "타격이 오는 중"; return false; }
        if (r.Dist > zone + P.DodgeReachPad) { why = "구역 밖"; return true; }
        if (r.HitMeAgo >= 0f && P.HitAgainSeconds - r.HitMeAgo >= P.EatGapSeconds) { why = $"피격 무적 {P.HitAgainSeconds - r.HitMeAgo:F2}초"; return true; }
        float next = AICombatScript.NextTellIn(r, out string src);
        if (next < 0f) { why = "다음 전조를 모름"; return false; }
        if (next >= P.EatGapSeconds) { why = $"쿨다운 {next:F2}초({src})"; return true; }
        why = $"다음 전조까지 {next:F2}초"; return false;
    }

    // Safe eat gap against a watched charger: never during anticipation/charging or when unread; open in vulnerable/recover,
    // or in Ready only when cooldown left >= EatGapSeconds.
    public static bool ChargeEatGap(ChargeView v, float dist, CommitProfile CP, CombatScriptParams P, out string why)
    {
        if (v == null) { why = "돌진 상태 모름"; return false; }
        if (v.phase == ChargePhase.Charging) { why = "돌진 중"; return false; }
        if (v.phase == ChargePhase.Anticipation) { why = "돌진 전조 중"; return false; }
        if (v.phase == ChargePhase.Vulnerable) { why = $"돌진 취약 {v.vulnLeft:F2}초"; return true; }
        if (v.phase == ChargePhase.Recover) { why = $"돌진 회복 {v.recoverLeft:F2}초"; return true; }
        if (v.phase == ChargePhase.Ready)
        {
            if (v.cooldownLeft >= P.EatGapSeconds) { why = $"돌진 쿨다운 {v.cooldownLeft:F2}초"; return true; }
            why = v.cooldownLeft < 0f ? "돌진 쿨다운 모름" : $"다음 돌진까지 {v.cooldownLeft:F2}초";
            return false;
        }
        why = "돌진 상태 모름"; return false;
    }

    // Combines charge and melee eat gaps: pure chargers use chargeGap alone, while mixed chargers require both gaps.
    public static bool CombineChargeEatGap(bool pureCharge, bool chargeGap, string chargeWhy, bool meleeGap, string meleeWhy, out string why)
    {
        if (pureCharge) { why = chargeWhy; return chargeGap; }
        why = !chargeGap ? chargeWhy : meleeWhy;
        return chargeGap && meleeGap;
    }

    static CombatCall Fight(string rule, string why) => new CombatCall { Decided = true, Fight = true, Rule = rule, Why = why };
    static CombatCall Leave(string rule, string why, bool health) => new CombatCall { Decided = true, Fight = false, Health = health, Rule = rule, Why = why };
}
