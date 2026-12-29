// AICombatFacts — 전투 스크립트 2a-1: the damage reckoning (design 4, design 2.4 '피할 수 없는 적'). Unity-free (core-tests CSF).
// The game's rules are those of the extraction 피해-계산.md (work/2026-11/2026-11-10-정보추출/피해-계산), read from the
// decompiled code there; the numbers that come from the game are read by S/AICombatRules.cs.
//
//   taken    a hit of one enemy on me: its damage (P1a, 전투 전종 설계 3.5.1-2: the charge body's window value; the larger of the
//            running entity's melee damage field and the kind's largest record damage; the level estimate; the known kinds near;
//            my weapon's level — 'half my max health' is gone; BaseOf) through my
//            armour (R02 the armour value, R06 trunc(d − min(d, y) × 0.75), R07 ① damage taken % ② less from bosses) and
//            the ±10 % spread (R07 ③); the one hit the rules count is the spread's HIGH end. When a hit of it was seen in
//            this fight and seen / reckoned centre is outside SeenRatioMin..Max, the seen hit counts instead — taken at
//            the high end of the spread around it (seen + max(1, trunc(10 %))): one seen hit may be from the low side
//            (검수 S3).
//   dealt    a swing of mine on it: seen in this fight (2 or more) → seen with this weapon before (AIVitals.HitStats,
//            2 or more) → the weapon's base damage × (1 + my damage % / 1000) (R04, no crit, no special %) through its
//            damage reduction (R11) on the reckoning only — a seen mean is already after one (재확인 R1); "no damage" only
//            from the reckoning. The counts use the spread's LOW end
//            (PerSwingLow = centre − max(1, trunc(10 %))): a swing count that decides "fight" must not be optimistic
//            (검수 S4); the leave rows use the same count (more swings = the safe side).
//   counts   hitsToKill = ceil(its health / a swing), hitsICanTake = ceil(my health / one hit) (≤ 1: one hit can down me)
//   avoid    design 2.4: an enemy whose wind-up, seen at its start range (a centre distance, as measured: 1.46~1.50 for
//            the Caveling's 1.5 — my radius is not added, 검수 N1), leaves no time to get out of its zone
//            AND whose shortest cycle (lower cooldown + wind-up + hit delay) does not fit one swing and the way out — it
//            can only be fought by being hit (the facts sentence: "이 적의 공격은 피하며 칠 수 없다")
// Not here: several enemies' sums for the question text (stage 3/5 — Sum* below are the design's formulas, kept for then).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// the player's condition effects the reckoning reads (the game's summed values; ConditionEffect index in [ ])
public struct CombatMyEffects
{
    public int Armor;                // [9]
    public int ArmorByMove;          // [52] ArmorAffectedByMovementSpeed
    public int MoveSpeed;            // [2] 1000 = +100 %
    public int ArmorPct;             // [37] 1000 = +100 %
    public int TakenPct;             // [97] DamageTakenPercentage, 1000 = +100 %
    public int LessFromBosses;       // [29] ReducedDamageFromBosses, 100 = all
    public int AllDamage, MeleeDamagePhysical, MeleeDamage;   // [33] [8] [116]: my melee swing's % (1000 = +100 %)
    public int RangeDamagePhysical;  // [22] PhysicalRangeDamage (1000 = +100 %)
    public int RangeDamage;          // [117] RangeDamage (1000 = +100 %)
    public int MeleeAttackSpeed;     // [40] MeleeAttackSpeed (1000 = +100 %)
    public int RangeAttackSpeed;     // [41] RangeAttackSpeed (1000 = +100 %)
    public int AttackSpeed;          // [65] AttackSpeed (1000 = +100 %)
    public int MiningSpeed;          // [39] MiningSpeed (1000 = +100 %)
    public int BossDamagePct;        // [55] DamagePercentageAgainstBosses (100 = +100 %)
    public bool Read;                // false: the effects could not be read (armour 0 is assumed — the hit is reckoned larger)
}

public struct CombatTakenIn
{
    public int Field;                // the running entity's melee damage (<= 0 unknown)
    public int Data;                 // the game facts' melee damage, normal difficulty (<= 0 unknown)
    public bool Boss;                // the attacker is a boss (R07 ②)
    public CombatMyEffects Me;
    public int MyMaxHp;              // (the lines; P1a: no longer the source of an unknown damage — 'half my max health' is gone)
    public int SeenMax;              // the largest hit of THIS enemy on me seen in this fight (0 none)
    // P1a (전투 전종 설계 개정 2, 3.5.1-2): the one hit's sources after ① seen. ② the charge body's kind (CapWindow): its window
    // value (Data, the record's charge damage); ③ the larger of the field and the kind's largest record damage (KindData: melee /
    // jump / range / charge / mortar, KindDataKind its kind) — a melee + ranged kind does not stop at its melee field; ④ the level
    // estimate (Level: the enemy's LevelCD); ⑤ the largest ③ of the known kinds seen lately (NearData); ⑥ the level estimate with
    // my weapon's item level (MyGearLevel; 1 when not read)
    public int KindData; public string KindDataKind;
    public bool CapWindow;
    public bool RangedKind;          // a ranged kind (a range / mortar attack)
    public bool BurnShot;            // its shot burns (BurnShotKind: the record's projectile is one of BurnProjectiles) — only then the margin is added
    public int DotSeen;              // the largest burn seen on me (value × ticks; 0 none) — a burning kind's margin when above the default
    public int Level, NearData, MyGearLevel;
}

// (2a-2: named CombatTaken in 2a-1 — that name is the design 5.3 event's, Core/AICombatEvents.cs)
public struct CombatHitTaken
{
    public int Base; public string BaseSrc;   // the damage before my armour and where it comes from: field / data / unknown
    public int ArmorValue;                    // y (R02)
    public int Centre, Min, Max;              // after armour and the % (R06, R07 ① ②) and the spread (R07 ③); 0 when unknown
    public int OneHit; public string Src;     // what the rules count: calc (= Max) / seen (the ratio was off) / unknown(half max)
    public int Dot;                           // e96808fd 실기 결함 1: what the ranged margin added to OneHit (0 none)
    public float Ratio;                       // seen / centre (-1: nothing seen or no centre)
}

public struct CombatDealtIn
{
    public int SeenSum, SeenN;        // my hits on this target in this fight
    public float StatsPerHit; public bool HasStats;   // AIVitals.HitStats of this weapon (n >= 2)
    public int WeaponBase;            // the weapon's base damage (<= 0 unknown)
    public CombatMyEffects Me;
    public int Reduction, MaxPerHit, MinPerHit; public bool HasReduction;   // its DamageReductionCD
    // 2d-1a (design-2d.md 4.6, 제안 14 정함 2026-11-19): a charging kind whose hits are capped out of its window (the brute: 1, 0 in
    // the window) — a swing is counted at its window value: the cap is left out of the reckoning, the seen mean holds window hits
    // only (the caller's), and this weapon's seen mean of other targets comes after the reckoning
    public bool CapWindow;
}

public struct CombatDealt
{
    public int PerSwing; public string Src;   // the centre; seen / stats / calc / unknown (PerSwing 0)
    public int PerSwingLow;                   // the spread's low end of it (R07 ③ around the centre): what the counts use
    public bool NoDamage;                     // the reckoning says a swing deals nothing (its reduction ≥ my damage, no minimum)
}

public enum CombatAvoid { Unknown, Avoidable, Unavoidable }

// One enemy's facts as the rules see them (made by S/AICombatRules.cs; the facts line and the record's JSON say them).
public struct CombatFightFacts
{
    public bool Ok;                    // made (false: something was missing — the rules see "unknown")
    public string Foe; public int FoeId, FoeHp, MyHp, MyMaxHp;
    public CombatHitTaken Taken; public CombatDealt Dealt;
    public int HitsToKill, HitsICanTake;   // int.MaxValue = cannot be reckoned (no damage / unknown)
    public CombatAvoid Avoid; public string AvoidWhy;
    public bool Boss, HasWeapon;
    public bool WeaponBroken, OtherWeapon;   // the fight's melee weapon is broken; another unbroken melee weapon is in the hotbar
}

public static class AICombatFacts
{
    static int R(double v) => (int)Math.Round(v, MidpointRounding.ToEven);   // the game rounds with math.round (to even)

    // R02: y = Armor; y += round(y × ([52] / 1000 × max(0, [2] / 1000))) when [52] > 0; y = round(y × (1 + [37] / 1000))
    public static int ArmorValue(in CombatMyEffects e)
    {
        int y = e.Armor;
        if (e.ArmorByMove > 0) y += R(y * (e.ArmorByMove / 1000.0 * Math.Max(0, e.MoveSpeed / 1000.0)));
        return R(y * (1.0 + e.ArmorPct / 1000.0));
    }

    // R06 and R07 ① ②: the centre of a hit of `d` on me
    public static int AfterArmor(int d, int y, int takenPct, int lessFromBosses, bool boss)
    {
        if (d <= 0) return 0;
        int n = Math.Min(d, Math.Max(0, y));
        int dmg = (int)(d - n * 0.75);                                     // trunc
        if (takenPct != 0) dmg = R(dmg * (1000.0 + Math.Min(900, takenPct)) / 1000.0);
        if (boss && lessFromBosses > 0) dmg = Math.Max(1, R(dmg * (100.0 - Math.Min(90, lessFromBosses)) / 100.0));
        return dmg;
    }

    // R07 ③: the spread around the centre: y = max(1, trunc(0.1 × |d|)), NextInt(max(1, d − y), d + y + 1)
    public static void Spread(int centre, out int min, out int max)
    {
        int y = Math.Max(1, (int)(0.1 * Math.Abs(centre)));
        min = Math.Max(1, centre - y); max = centre + y;
    }

    // P1a (3.5.1-2 ④): the game's damage of a level (MeleeAttackStateAuthoring LevelToDamage: round(max(1, L^1.15) × 13 × m)) with
    // m = EstimateLevelMult — the hit of an enemy whose damage is not known
    public static int LevelEstimate(int level, CombatScriptParams P) => R(Math.Max(1.0, Math.Pow(Math.Max(1, level), 1.15)) * 13.0 * P.EstimateLevelMult);

    // Largest normal-difficulty record damage over player-hitting attacks, mortar, explosions, and explodeOnImpact pattern damage.
    public static int KindOneHit(GameFactsMonster gm, out string kind)
    {
        kind = ""; int best = 0;
        if (gm == null) return 0;
        foreach (var at in gm.attacks)
        {
            if (at.disabled == true || at.kind == "damageObject") continue;
            if (at.damage.HasValue && at.damage.Value > best && (at.kind == "melee" || at.kind == "jump" || at.kind == "range" || at.kind == "charge" || at.kind == "mortar" || at.kind == "explode" || at.kind == "snake"))
            {
                best = at.damage.Value; kind = at.kind;
            }
        }
        if (gm.mortar != null && gm.mortar.damage.HasValue && gm.mortar.damage.Value > best) { best = gm.mortar.damage.Value; kind = "mortar"; }
        foreach (var e in gm.explosions)
            if (e.damage.HasValue && e.damage.Value > best) { best = e.damage.Value; kind = "explode"; }
        foreach (var p in gm.patternDamages)
            if (p.disabled != true && p.pattern == "explodeOnImpact.damage" && p.damage.HasValue && p.damage.Value > best) { best = p.damage.Value; kind = "explode"; }
        return best;
    }

    // TPC 실기 결함 1: a kind's ranged reach from its record — the largest range attack's max distance (unlimited: 30), the mortar's
    // target distance; 0 none
    public static float KindRangeMax(GameFactsMonster gm)
    {
        float r = 0f;
        if (gm == null) return 0f;
        foreach (var a in gm.attacks)
            if (a.kind == "range") r = Math.Max(r, a.rangeUnlimited == true ? 30f : a.rangeMax ?? 0f);
        if (gm.mortar != null && gm.mortar.targetDistanceMax.HasValue) r = Math.Max(r, gm.mortar.targetDistanceMax.Value);
        return r;
    }

    // the projectiles of the kinds whose shot puts a burn on me (each of them has ApplyBurning in its initial conditions; the extraction
    // read here does not carry it): FireballProjectile 9201 (CavelingShaman, ShamanBoss), SmallFireballProjectile 9204 (LavaButterfly),
    // VoidCavelingShamanProjectile 3552 (VoidCavelingShaman). Every other projectile adds no burn margin.
    public static readonly int[] BurnProjectiles = { 9201, 9204, 3552 };
    public static bool BurnProjectile(int? id) => id.HasValue && Array.IndexOf(BurnProjectiles, id.Value) >= 0;
    // a kind whose shot burns: a range attack (not switched off) or its mortar shoots one of BurnProjectiles
    public static bool BurnShotKind(GameFactsMonster gm)
    {
        if (gm == null) return false;
        foreach (var a in gm.attacks) if (a.kind == "range" && a.disabled != true && BurnProjectile(a.projectileId)) return true;
        return gm.mortar != null && BurnProjectile(gm.mortar.projectileId);
    }

    // TPC 실기 결함 5: the one-hit inputs of a kind from its game facts record alone, as the sense fills them (AICombatSense.KindOf:
    // the melee data, else the charge body's charge damage; the kind's largest record damage; the charge window) — no running
    // entity (Field -1, no level). The test command 'hp onehit' reckons with this, so it sets the health the script reckons with
    public static CombatTakenIn TakenInFromFacts(GameFactsMonster gm, string kind)
    {
        var i = new CombatTakenIn { Field = -1, Data = -1 };
        if (gm == null) return i;
        var ma = gm.attacks.Find(x => x.kind == "melee");
        if (ma != null) { if (ma.damage.HasValue) i.Data = ma.damage.Value; }
        else if (AICombatCommit.Takes(kind)) { var ca = gm.attacks.Find(x => x.kind == "charge"); i.Data = AICombatCommit.ChargeDataDamage(ca != null ? ca.damage : null); }
        i.KindData = KindOneHit(gm, out i.KindDataKind);
        i.CapWindow = AICombatCommit.HasCapWindow(kind);
        i.Boss = gm.isBoss == true;
        i.RangedKind = KindRangeMax(gm) > 0f || gm.attacks.Exists(x => x.kind == "range");   // e96808fd 실기 결함 1
        i.BurnShot = BurnShotKind(gm);
        return i;
    }

    // the one hit's base before my armour (3.5.1-2 ②~⑥, the first that exists) and where it comes from
    public static int BaseOf(in CombatTakenIn i, CombatScriptParams P, out string src)
    {
        if (i.CapWindow && i.Data > 0) { src = "charge-window"; return i.Data; }                     // ② the charge body's kind (as before)
        int data = Math.Max(i.Data, i.KindData);
        string kind = i.KindData >= i.Data && i.KindData > 0 && !string.IsNullOrEmpty(i.KindDataKind) ? i.KindDataKind : "melee";
        if (i.Field > 0 || data > 0) { src = i.Field >= data ? "field" : "data:" + kind; return Math.Max(i.Field, data); }   // ③
        if (i.Level > 0) { src = "estimate:level" + i.Level; return LevelEstimate(i.Level, P); }    // ④
        if (i.NearData > 0) { src = "estimate:near"; return i.NearData; }                          // ⑤
        int gear = i.MyGearLevel > 0 ? i.MyGearLevel : 1;                                          // ⑥ (no weapon level read: level 1)
        src = "estimate:mygear" + gear; return LevelEstimate(gear, P);
    }

    public static CombatHitTaken Taken(in CombatTakenIn i, CombatScriptParams P)
    {
        var t = new CombatHitTaken { Ratio = -1f, BaseSrc = "unknown", Src = "unknown" };
        t.Base = BaseOf(i, P, out t.BaseSrc);
        t.ArmorValue = i.Me.Read ? ArmorValue(i.Me) : 0;
        if (t.Base > 0)
        {
            t.Centre = AfterArmor(t.Base, t.ArmorValue, i.Me.Read ? i.Me.TakenPct : 0, i.Me.Read ? i.Me.LessFromBosses : 0, i.Boss);
            Spread(t.Centre, out t.Min, out t.Max);
            t.OneHit = t.Max; t.Src = "calc";
            if (i.SeenMax > 0 && t.Centre > 0)
            {
                t.Ratio = i.SeenMax / (float)t.Centre;
                if (t.Ratio < P.SeenRatioMin || t.Ratio > P.SeenRatioMax) { t.OneHit = SeenHigh(i.SeenMax); t.Src = "seen"; }
            }
        }
        else if (i.SeenMax > 0) { t.OneHit = SeenHigh(i.SeenMax); t.Src = "seen"; }
        // a ranged kind whose shot burns: its hit with the burn after it (the extraction has no projectile conditions: the margin
        // tick × ticks of the measured burn, or the burn seen on me when larger)
        if (i.RangedKind && i.BurnShot && t.OneHit > 0) { t.Dot = Math.Max(P.RangedDotTick * P.RangedDotTicks, i.DotSeen); t.OneHit += t.Dot; }
        return t;
    }
    // ace247e3 실기 결함 1: the ticks a burn with `left` seconds still gives (R20: the first after 1 s, then every 2 s)
    public static int BurnTicks(float left) => !(left > 0f) ? 0 : 1 + (int)Math.Floor(Math.Max(0f, left - 1f) / 2f);
    // 1378e7fe 실기 결함 2: the burn on me — ConditionID 29 Burning (AIGameFacts / AIGearKgData; 16 is its ConditionEffect index)
    public const int BurningConditionId = 29;
    public static bool IsBurning(int conditionId, string name) => conditionId == BurningConditionId || name == "Burning";
    // … the ticks of a burn seen on me: from its time left when known, at least 1; not timed (or not read): the default ticks
    public static int SeenBurnTicks(float left, CombatScriptParams P) => left > 0f ? Math.Max(1, BurnTicks(left)) : P.RangedDotTicks;
    // the `taken src=` word of the lines: seen, or the base's source (+dot: the ranged margin is in it)
    public static string SrcWord(in CombatHitTaken t) => (t.Src == "seen" ? "seen" : t.BaseSrc ?? "unknown") + (t.Dot > 0 ? "+dot" + t.Dot : "");

    // a seen hit as the one the rules count: the high end of the spread around it (검수 S3)
    public static int SeenHigh(int seen) { Spread(seen, out _, out int max); return max; }

    // R11: what a swing of `damage` deals through its DamageReductionCD
    public static int Dealt(int damage, int reduction, int maxPerHit, int minPerHit) => AIHandCapabilities.PerHit(damage, reduction, maxPerHit, minPerHit);

    public const float DefaultMeleeCooldown = 0.4f;
    public const float DefaultRangedCooldown = 0.7f;
    public const float MinWeaponCooldown = 0.1f;
    public const float MinAttackSpeedMult = 0.1f;

    // Effective attack cooldown adjusted by attack/mining speed modifiers (1000 = +100%).
    public static float EffectiveCooldown(float baseCooldown, bool ranged, bool isMiningTool, in CombatMyEffects me)
    {
        float cd = baseCooldown > 0f ? baseCooldown : (ranged ? DefaultRangedCooldown : DefaultMeleeCooldown);
        if (!me.Read) return Math.Max(MinWeaponCooldown, cd);
        int spd = ranged ? (me.RangeAttackSpeed + me.AttackSpeed)
            : (isMiningTool ? me.MiningSpeed : (me.MeleeAttackSpeed + me.AttackSpeed));
        float mult = Math.Max(MinAttackSpeedMult, 1f + spd / 1000f);
        return Math.Max(MinWeaponCooldown, cd / mult);
    }

    // Per-hit damage after damage%, boss damage% (100 = +100%), and optional target DamageReductionCD.
    public static int PerHitDamage(int weaponBase, bool ranged, bool isBoss, in CombatMyEffects me, bool hasReduction, int reduction, int maxPerHit, int minPerHit)
    {
        if (weaponBase <= 0) return 0;
        int dmgPct = me.Read
            ? me.AllDamage + (ranged ? me.RangeDamagePhysical + me.RangeDamage : me.MeleeDamagePhysical + me.MeleeDamage)
            : 0;
        double raw = weaponBase * Math.Max(0.0, 1.0 + dmgPct / 1000.0);
        if (isBoss && me.Read && me.BossDamagePct != 0)
            raw *= Math.Max(0.0, 1.0 + me.BossDamagePct / 100.0);
        int pre = Math.Max(0, R(raw));
        return hasReduction ? Dealt(pre, reduction, maxPerHit, minPerHit) : pre;
    }

    // Effective DPS combining PerHitDamage and EffectiveCooldown (single source for melee/ranged comparison).
    public static float EffectiveDps(int weaponBase, float baseCooldown, bool ranged, bool isMiningTool, bool isBoss, in CombatMyEffects me, bool hasReduction, int reduction, int maxPerHit, int minPerHit)
    {
        int hit = PerHitDamage(weaponBase, ranged, isBoss, in me, hasReduction, reduction, maxPerHit, minPerHit);
        if (hit <= 0) return 0f;
        return hit / EffectiveCooldown(baseCooldown, ranged, isMiningTool, in me);
    }

    public static CombatDealt PerSwing(in CombatDealtIn i)
    {
        var d = new CombatDealt { Src = "unknown" };
        int dmg;
        if (i.SeenN >= 2 && i.SeenSum > 0) { dmg = (int)Math.Round(i.SeenSum / (double)i.SeenN); d.Src = "seen"; }   // seen on THIS target: its reduction is in it
        else if (i.CapWindow && i.WeaponBase > 0)
        {
            // 제안 14: the window value — the weapon's damage through its reduction without the cap (the iron sword ~160, measured)
            int pct = i.Me.Read ? i.Me.AllDamage + i.Me.MeleeDamagePhysical + i.Me.MeleeDamage : 0;
            dmg = R(i.WeaponBase * Math.Max(0.0, 1.0 + pct / 1000.0)); d.Src = "calc-window";
            if (i.HasReduction) dmg = Dealt(dmg, i.Reduction, 0, i.MinPerHit);
            d.NoDamage = dmg <= 0;
        }
        else if (i.HasStats && i.StatsPerHit > 0f)
        {
            // this weapon's mean seen before: observed health losses, i.e. ALREADY after a target's reduction (maybe another
            // kind's) — no reduction is taken off again and it never says "no damage" (재확인 R1: 42 seen − 120 would have
            // skipped an enemy we do hurt). Only the swing counts use it.
            dmg = Math.Max(1, (int)Math.Round(i.StatsPerHit)); d.Src = "stats";
        }
        else if (i.WeaponBase > 0)
        {
            int pct = i.Me.Read ? i.Me.AllDamage + i.Me.MeleeDamagePhysical + i.Me.MeleeDamage : 0;
            dmg = R(i.WeaponBase * Math.Max(0.0, 1.0 + pct / 1000.0)); d.Src = "calc";
            if (i.HasReduction) dmg = Dealt(dmg, i.Reduction, i.MaxPerHit, i.MinPerHit);   // this target's DamageReductionCD (R11)
            d.NoDamage = dmg <= 0;                                                          // "no damage" only from the reckoning
        }
        else return d;
        d.PerSwing = Math.Max(0, dmg);
        if (d.PerSwing > 0) { Spread(d.PerSwing, out int lo, out _); d.PerSwingLow = lo; }
        return d;
    }

    public static int HitsToKill(int hp, int perSwing) => perSwing <= 0 ? int.MaxValue : hp <= 0 ? 0 : (hp + perSwing - 1) / perSwing;
    public static int HitsICanTake(int myHp, int oneHit) => oneHit <= 0 ? int.MaxValue : myHp <= 0 ? 0 : (myHp + oneHit - 1) / oneHit;
    // design 4 (several enemies, for the question text later): Σ hitsToKill, and ceil(my health / Σ the one hits of those that target me)
    public static int SumHitsToKill(IEnumerable<int> hits) { long s = 0; foreach (int h in hits) { if (h == int.MaxValue) return int.MaxValue; s += h; } return s > int.MaxValue ? int.MaxValue : (int)s; }
    public static int HitsICanTakeAll(int myHp, IEnumerable<int> oneHits) { long s = 0; foreach (int h in oneHits) if (h > 0) s += h; return s <= 0 ? int.MaxValue : HitsICanTake(myHp, (int)Math.Min(int.MaxValue, s)); }

    // design 2.4: can this enemy's melee attack be dodged while fighting it?
    //   (a) seen standing at its start range, the way out of its zone (ExitSeconds(zone − range, 0)) is longer than its
    //       wind-up + the hit delay, AND
    //   (b) its shortest cycle (lower cooldown + wind-up + hit delay) is shorter than one swing from swing reach and the way
    //       out (ExitSeconds(zone − swing reach, a whole swing) + Margin)
    // → Unavoidable. No wind-up, no start range or no zone → Unknown; an unknown lower cooldown counts as 0 (the safe side).
    public static CombatAvoid Avoidable(float range, float zone, float anticipation, float cooldownMin, float swingLen, CombatScriptParams P, out string why)
    {
        string f(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        if (!(range > 0f) || !(zone > 0f) || !(anticipation >= 0f)) { why = "모름(사거리·전조·구역 중 못 읽은 값)"; return CombatAvoid.Unknown; }
        float budget = anticipation + P.VictimHitDelay;
        float start = range;                                                     // the centre distance its wind-up starts at (design 2.4: Z − range)
        float exitStanding = AICombatScript.ExitSeconds(zone - start, 0f, P);
        float cycle = Math.Max(0f, cooldownMin) + budget;
        float strikeAndOut = AICombatScript.ExitSeconds(zone - P.SwingReach, swingLen > 0f ? swingLen : P.SwingSeconds, P) + P.Margin;
        bool a = exitStanding > budget, b = cycle < strikeAndOut;
        why = $"서서 나가기 {f(exitStanding)}초 / 전조+판정 {f(budget)}초; 가장 짧은 주기 {f(cycle)}초 / 한 번 치고 나가기 {f(strikeAndOut)}초";
        return a && b ? CombatAvoid.Unavoidable : CombatAvoid.Avoidable;
    }

    // Evaluates avoidability using the enemy's actual attack profile (melee timing, charge profile, or jump profile).
    public static CombatAvoid AvoidableForKind(bool melee, float range, float zone, float anticipation, float cooldownMin, float swingLen, JumpProfile jumpP, CommitProfile commitP, CombatScriptParams P, out string why)
    {
        if (melee) return Avoidable(range, zone, anticipation, cooldownMin, swingLen, P, out why);
        string f(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        if (commitP != null && commitP.Anticipation > 0f && commitP.HitReach > 0f)
        {
            float walk = Math.Max(0.1f, P.Walk);
            float tClear = commitP.StartDelay + (commitP.HitReach + commitP.SideMargin) / walk;
            float budget = commitP.Anticipation + P.VictimHitDelay;
            why = $"돌진 옆회피 {f(tClear)}초 / 전조+판정 {f(budget)}초 ({commitP.Source})";
            return tClear <= budget ? CombatAvoid.Avoidable : CombatAvoid.Unavoidable;
        }
        if (jumpP != null && jumpP.Air > 0f && jumpP.Range > 0f)
        {
            float reach = jumpP.Reach(P.Walk);
            float need = jumpP.ClearTiles + jumpP.ClearPad;
            why = $"점프 체공 이동 {f(reach)}칸 / 안전거리 {f(need)}칸 ({jumpP.Source})";
            return jumpP.CanClear(P.Walk) ? CombatAvoid.Avoidable : CombatAvoid.Unavoidable;
        }
        return Avoidable(range, zone, anticipation, cooldownMin, swingLen, P, out why);
    }

    // ---- JSON for the yes/no record (AIYesNo.NoteCode facts, AIYesNo.Note outcome): one strict JSON object
    public static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var b = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') { b.Append('\\').Append(c); }
            else if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else b.Append(c);
        }
        return b.ToString();
    }
    static string N(int v) => v == int.MaxValue ? "null" : v.ToString(CultureInfo.InvariantCulture);
    static string Fl(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "null" : v.ToString("0.###", CultureInfo.InvariantCulture);

    // the facts a rule decided from (what the record keeps for fitting thresholds later)
    public static string FactsJson(in CombatFightFacts f, in CombatCall call, bool acted, int fightN)
    {
        var t = f.Taken; var d = f.Dealt;
        return "{\"fight\":" + fightN + ",\"foe\":\"" + Esc(f.Foe) + "\",\"foeHp\":" + f.FoeHp + ",\"myHp\":" + f.MyHp + ",\"myMaxHp\":" + f.MyMaxHp
            + ",\"hitsToKill\":" + N(f.HitsToKill) + ",\"hitsICanTake\":" + N(f.HitsICanTake)
            + ",\"oneHit\":" + t.OneHit + ",\"oneHitSrc\":\"" + Esc(t.Src) + "\",\"base\":" + t.Base + ",\"baseSrc\":\"" + Esc(t.BaseSrc) + "\",\"armor\":" + t.ArmorValue
            + ",\"takenMin\":" + t.Min + ",\"takenMax\":" + t.Max + ",\"seenRatio\":" + (t.Ratio >= 0f ? Fl(t.Ratio) : "null")
            + ",\"perSwing\":" + d.PerSwing + ",\"perSwingLow\":" + d.PerSwingLow + ",\"perSwingSrc\":\"" + Esc(d.Src) + "\",\"avoid\":\"" + f.Avoid + "\",\"boss\":" + (f.Boss ? "true" : "false")
            + ",\"weapon\":" + (f.HasWeapon ? "true" : "false") + ",\"weaponBroken\":" + (f.WeaponBroken ? "true" : "false")
            + ",\"rule\":\"" + Esc(call.Rule) + "\",\"ruleAnswer\":\"" + (call.Decided ? (call.Fight ? "fight" : "leave") : "none") + "\",\"health\":" + (call.Health ? "true" : "false")
            + ",\"acted\":" + (acted ? "true" : "false") + ",\"heldBack\":" + (call.Decided && !call.Fight && !acted ? "true" : "false") + "}";
    }

    // the fight's outcome (Note, once per engage stretch)
    public static string OutcomeJson(bool taken, bool killed, float secondsToKill, int hpStart, int hpEnd, int hits, bool downed, bool released, string releaseWhy, string engageRule, string retreatRule, string leaveRule = "", bool fled = false, bool escaped = false)
    {
        int endHp = downed ? 0 : hpEnd;
        return "{\"taken\":" + (taken ? "true" : "false") + ",\"killed\":" + (killed ? "true" : "false") + ",\"secondsToKill\":" + (secondsToKill >= 0f ? Fl(secondsToKill) : "null")
            + ",\"hpStart\":" + hpStart + ",\"hpEnd\":" + endHp + ",\"hpLost\":" + Math.Max(0, hpStart - endHp) + ",\"hits\":" + hits + ",\"downed\":" + (downed ? "true" : "false")
            + ",\"released\":" + (released ? "true" : "false") + ",\"releaseWhy\":\"" + Esc(releaseWhy) + "\",\"engageRule\":\"" + Esc(engageRule) + "\",\"retreatRule\":\"" + Esc(retreatRule) + "\",\"leaveRule\":\"" + Esc(leaveRule)
            + "\",\"fled\":" + (fled ? "true" : "false") + ",\"escaped\":" + (escaped ? "true" : "false") + "}";
    }

    // one text for the take / rule lines
    public static string Text(in CombatFightFacts f)
    {
        var t = f.Taken; var d = f.Dealt;
        string n(int v) => v == int.MaxValue ? "?" : v.ToString(CultureInfo.InvariantCulture);
        return $"hitsToKill={n(f.HitsToKill)} hitsICanTake={n(f.HitsICanTake)} oneHit={t.OneHit}({t.Src}; base {t.Base} {t.BaseSrc}, armor {t.ArmorValue}, taken {t.Min}~{t.Max}{(t.Dot > 0 ? ", +dot " + t.Dot : "")}{(t.Ratio >= 0f ? ", seen/centre " + t.Ratio.ToString("0.00", CultureInfo.InvariantCulture) : "")}) perSwing={d.PerSwing}(low {d.PerSwingLow}, {d.Src}) foeHp={f.FoeHp} myHp={f.MyHp}/{f.MyMaxHp} avoid={f.Avoid}";
    }
}
