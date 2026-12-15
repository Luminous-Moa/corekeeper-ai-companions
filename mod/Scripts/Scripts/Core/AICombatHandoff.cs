// AICombatHandoff — 전투 스크립트 2c-p (2026-11-15; design: session 코어키퍼-AI-캐릭터 work/2026-11/
// 2026-11-15-원거리스크립트-설계/design-2c.md 개정 3, 8.3 · 16.2; review design-2c-review.md 2판 재검수 중-B). Unity-free (CHO).
//
//   CategoryOf   design 16.2: the category of ONE fight (the enemy that targets me, how many do, my arms) — the same inputs the
//                heavy observation's safety valve reads. 2c-p only needs it for "is this fight the script's now" (the take /
//                the re-take after a safety hold) and for the lines; the decision model's choices do NOT call it yet
//                (removing the model's attack options per category is a later step — ModelMayAttack is not here).
//   ScriptTakes  whether the script takes that category at this stage (2c-p: ① melee 1:1 and ③ no weapon at all — it runs).
//                2d-1a (design-2d.md 개정 2, 4.7 / H13): ⑦a too when the kind is the charge body's (commitKnown: MushroomBrute and
//                no combatcommit.off). ⑦b jump kinds wait for 2d-2, ⑧ bosses stay the decision model's (사용자 결정 E5 (b), A2).
//   Answer       design 8.3: the script's own answer for combat handoff branches.
//                'no progress' → run away, a non-health leave with no way to run → CannotFleeAnswer (fight on / hold / retry).
//                The emergency branch (exceptions, the host's stop) uses HandBack; a hurt with no threat is handled locally.
using System;

// design 16.2. ④ (magic weapons only) needs the 2c-1 ranged candidate; until then a magic weapon is an "other arm" (②).
public enum CombatFightCategory
{
    None,          // no enemy targets me and none is after the host or a mate
    Melee1,        // ① one melee-only kind targets me, I have a melee weapon / damaging tool
    RangedOnly,    // ② … no melee weapon but another arm (2c-1 takes it)
    NoWeapon,      // ③ … no arm at all (the script runs away)
    MagicOnly,     // ④ (2c-1)
    Guard,         // ⑤ enemies after the host or a mate only
    Many,          // ⑥ two or more target me and the many body does not take it (a boss among them: the boss's flight)
    Charge,        // ⑦a a charging kind (2d-1)
    Jump,          // ⑦b a jumping kind (2d-2)
    OtherKind,     // ⑦c ranged / mortar / touch / no attack / its melee switched off (stage 7)
    SlimeBoss,     // ⑧a a jumping boss (2d-3)
    Boss,          // ⑧b any other boss
    UnknownKind,   // ⑨ the components not read, or the game facts do not know it (or know several)
    Ranged,        // ⑦r (R 몸 2026-11-23, 설계 3.3 R): a melee + straight-shot kind the R body takes (AICombatRange.Ok) — before it ⑦c
    ManyRanged,    // the many body (Core/AICombatMany.cs): two or more target me, no boss — it starts with a straight-shot ranged weapon (⑥r) or in melee (⑥m); also one enemy left of a many fight
}

// design 8.3: the branches where the script handed the fight back before 2c-p
public enum CombatHandBranch
{
    SafetyRefused,          // the safety valve (ManyThreats / Unsupported / UnknownKind) at the take or while in charge
    Stuck,                  // 15 s: the target's health unchanged and no hit on me (StuckReleaseSeconds)
    NonHealthCannotFlee,    // a leave not for health (no damage, no progress, …) and no way to run
    NoThreatHurt,           // hurt for 2 s with no threat (poison, a floor) — no fight
    Emergency,              // the second exception, the restart limit, the host's /ai stop
}

public enum CombatHandAnswer
{
    None,          // no override answer (never hands back to the decision model)
    SafetyHold,    // legacy enum value (no longer emitted by the combat script)
    Flee,          // the script runs away (the flight body; with no way to run the NonHealthCannotFlee answer follows)
    FightOn,       // the script takes / keeps the fight with the fighting body
    Hold,          // the script takes the fight and holds its place: dodge and bait, never strike
    HandBack,      // emergency hand-back marker
    FleeRetry,     // P1a (3.5.1-4): no way to run and no body for the category — the script keeps the fight, tries the flight again every second and dodges meanwhile
}

public struct CombatCategoryIn
{
    public int Mine;                 // threat enemies that target me (read afresh at the observation)
    public int Others;               // threat enemies after the host or a mate
    public CombatThreatInfo Foe;     // the one that targets me (Mine == 1)
    public bool HasMelee;            // a usable melee weapon or damaging tool (hotbar or bag)
    public bool HasOtherArm;         // 원거리 R1: a ranged candidate (Core/AICombatFire.RangedOk, not worn — AICombatArms.Ranged)
    public bool HasOddArm;           // 원거리 R1: another unbroken distance weapon that is no candidate (a staff, a mortar, a tome …): ④
    public bool ManyBody;            // the many body takes it (the observation's run.Many: ManyBodyOk, or one enemy left of a many fight)
}

public static class AICombatHandoff
{
    // the categories the script takes at this stage (2c-p)
    // P2 (전투 전종 설계 3.3 J): ⑦b too — the jump body (Core/AICombatJump.cs) takes a kind whose only attack is a jump
    public static bool ScriptTakes(CombatFightCategory c, bool commitKnown = false) => c == CombatFightCategory.Melee1 || c == CombatFightCategory.NoWeapon || c == CombatFightCategory.RangedOnly || c == CombatFightCategory.MagicOnly || c == CombatFightCategory.Charge && commitKnown || c == CombatFightCategory.Jump || c == CombatFightCategory.Ranged || c == CombatFightCategory.ManyRanged;

    // Name-based boss fallback for ambiguous/part ids lacking a Boss record flag.
    public static bool IsBossName(string name) => !string.IsNullOrEmpty(name) && name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;

    // Classifies one fight: boss takes priority over count, ManyBody, and unknown/ambiguous facts.
    public static CombatFightCategory CategoryOf(in CombatCategoryIn c)
    {
        if (c.Mine <= 0) return c.Others > 0 ? CombatFightCategory.Guard : CombatFightCategory.None;
        var t = c.Foe;
        string other = t.OtherAttacks ?? "";
        bool jumps = t.Jump || Has(other, "jump") || Has(other, "bossJump");
        if (t.Boss) return jumps ? CombatFightCategory.SlimeBoss : CombatFightCategory.Boss;
        if (c.Mine > 1) return c.ManyBody ? CombatFightCategory.ManyRanged : CombatFightCategory.Many;
        if (c.ManyBody) return CombatFightCategory.ManyRanged;
        if (!t.Known || t.Facts != GameFactsHit.Found) return CombatFightCategory.UnknownKind;
        if (AICombatScript.CommitOk(t)) return CombatFightCategory.Charge;
        if (t.Charge || Has(other, "charge")) return CombatFightCategory.OtherKind;
        if (jumps) return AICombatKind.JumpTellOk(t.JumpTell) ? CombatFightCategory.Jump : CombatFightCategory.OtherKind;
        if (AICombatRange.Ok(t)) return CombatFightCategory.Ranged;
        if (other != "" || t.Range || t.Touch || !t.Melee || t.MeleeDisabled) return CombatFightCategory.OtherKind;
        return c.HasMelee ? CombatFightCategory.Melee1 : c.HasOtherArm ? CombatFightCategory.RangedOnly : c.HasOddArm ? CombatFightCategory.MagicOnly : CombatFightCategory.NoWeapon;
    }
    static bool Has(string list, string kind)
    {
        foreach (var k in list.Split(',')) if (k.Trim() == kind) return true;
        return false;
    }

    // Script answers for combat handoff branches (no decider hand-off; stuck runs away for every category including Charge).
    public static CombatHandAnswer Answer(CombatHandBranch b, CombatFightCategory c, bool retakeOn = true)
    {
        switch (b)
        {
            case CombatHandBranch.SafetyRefused: return CombatHandAnswer.None;
            case CombatHandBranch.Stuck: return CombatHandAnswer.Flee;
            case CombatHandBranch.NonHealthCannotFlee: return CannotFleeAnswer(c, c != CombatFightCategory.NoWeapon && c != CombatFightCategory.MagicOnly);
            case CombatHandBranch.Emergency: return CombatHandAnswer.HandBack;
            default: return CombatHandAnswer.None;
        }
    }

    // Categories with a fighting body (OtherKind / UnknownKind share the common Many/Guess body).
    public static bool HasBody(CombatFightCategory c)
    {
        switch (c)
        {
            case CombatFightCategory.Melee1:
            case CombatFightCategory.RangedOnly:
            case CombatFightCategory.NoWeapon:
            case CombatFightCategory.MagicOnly:
            case CombatFightCategory.Charge:
            case CombatFightCategory.Jump:
            case CombatFightCategory.Ranged:
            case CombatFightCategory.ManyRanged:
            case CombatFightCategory.OtherKind:
            case CombatFightCategory.UnknownKind:
                return true;
            default: return false;
        }
    }

    // ⑥r (design 3.1판 2.3, N2): a category one enemy that targets me makes, with a body (the ⑥r → 1:1 shift goes only to one of these)
    public static bool OneOnOne(CombatFightCategory c)
        => c == CombatFightCategory.Melee1 || c == CombatFightCategory.RangedOnly || c == CombatFightCategory.MagicOnly || c == CombatFightCategory.NoWeapon
           || c == CombatFightCategory.Charge || c == CombatFightCategory.Jump || c == CombatFightCategory.Ranged;

    // ⑥r (design 3.1판 2.3, B1 — HEAD 결정): the shift of a fight in charge between 1:1 and ⑥r, inside the script (no retake, no hold).
    //   1:1 → ⑥r at once (a dodge under way first: dodging → wait); ⑥r → 1:1 when a real 1:1 category has been seen ManySettleSeconds in a row
    //   (seenSince: when it was first seen so, -1 not); anything else (None, Guard, Many, other 1:1 pairs): no shift.
    public static bool ShiftDue(CombatFightCategory now, CombatFightCategory seen, float seenFor, bool dodging, CombatScriptParams P)
    {
        if (dodging || now == seen) return false;
        if (seen == CombatFightCategory.ManyRanged) return OneOnOne(now);
        if (now == CombatFightCategory.ManyRanged) return OneOnOne(seen) && seenFor >= P.ManySettleSeconds - 1e-4f;
        return false;
    }

    // Answer when flight cannot start: bosses or categories without a body retry flight; others fight on with a weapon or hold.
    public static CombatHandAnswer CannotFleeAnswer(CombatFightCategory c, bool hasArm, bool bossFlee = false)
    {
        if (bossFlee || c == CombatFightCategory.Boss || c == CombatFightCategory.SlimeBoss || !HasBody(c)) return CombatHandAnswer.FleeRetry;
        return hasArm ? CombatHandAnswer.FightOn : CombatHandAnswer.Hold;
    }

    // the category's word on the lines (cat=①…)
    public static string Word(CombatFightCategory c)
    {
        switch (c)
        {
            case CombatFightCategory.Melee1: return "①melee";
            case CombatFightCategory.RangedOnly: return "②rangedOnly";
            case CombatFightCategory.NoWeapon: return "③noWeapon";
            case CombatFightCategory.MagicOnly: return "④magicOnly";
            case CombatFightCategory.Guard: return "⑤guard";
            case CombatFightCategory.Many: return "⑥many";
            case CombatFightCategory.ManyRanged: return "⑥r-manyRanged";
            case CombatFightCategory.Charge: return "⑦a-charge";
            case CombatFightCategory.Jump: return "⑦b-jump";
            case CombatFightCategory.OtherKind: return "⑦c-other";
            case CombatFightCategory.Ranged: return "⑦r-range";
            case CombatFightCategory.SlimeBoss: return "⑧a-slimeBoss";
            case CombatFightCategory.Boss: return "⑧b-boss";
            case CombatFightCategory.UnknownKind: return "⑨unknown";
            default: return "-";
        }
    }
}
