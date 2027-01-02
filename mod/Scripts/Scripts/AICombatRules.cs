// AICombatRules — 전투 스크립트 2a-1: the game's numbers into the damage reckoning (Core/AICombatFacts.cs) and the
// decision points (Core/AICombatDecide.cs), the lines, and the yes/no record (AIYesNo.NoteCode / Note — the common caller
// is only called, never changed). Runs unless AIPlayers/combatscript.off exists (기본 켬), from the brain hook's observation when
// it is about to take a fight (Engage) and from the fighting body every RuleSeconds (Escape); nothing here with the
// switch off, and nothing while combatwatch.on asks for watching only (the hook does not observe then, the body never runs).
//   record keys (design 3.1): engage:e<enemy>:<fight> ("combat.engage", yes = fight), retreat:e<enemy>:<fight>
//   ("combat.retreat", yes = the rule said leave — acted or held back is in the facts); the fight's outcome is one Note on the engage key at its round line.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public struct CombatGuardEval
{
    public bool Allow;
    public int ArmSlot;
    public bool UseRanged;
    public bool RangedKiteOnly;
    public bool BareHand;
    public string Rule;
    public int PerSwing;
    public int HitsICanTake;
    public int MaxHpHitsICanTake;
    public GuardBreachPlan BreachPlan;
    public string Why;
}

public static class AICombatRules
{
    private static readonly Dictionary<string, (float at, CombatMyEffects e)> _me = new Dictionary<string, (float, CombatMyEffects)>(StringComparer.Ordinal);
    private static float _errAt = -99f;
    private static int _breachCacheFrame = -1;
    private static string _breachCacheAgent = "";
    private static int2 _breachCacheMe;
    private static int2 _breachCacheFoe;
    private static GuardBreachPlan _breachCachePlan;

    // my condition effects (the game's sums), read again after 0.5 s
    public static CombatMyEffects MyEffects(World server, Entity player, float now)
    {
        string id = AIAgent.Cur.Id ?? "";
        if (_me.TryGetValue(id, out var c) && now >= c.at && now - c.at < 0.5f) return c.e;
        var e = new CombatMyEffects();
        try
        {
            e.Armor = V(ConditionEffect.Armor, player, server); e.ArmorByMove = V(ConditionEffect.ArmorAffectedByMovementSpeed, player, server);
            e.MoveSpeed = V(ConditionEffect.MovementSpeed, player, server); e.ArmorPct = V(ConditionEffect.ArmorPercentage, player, server);
            e.TakenPct = V(ConditionEffect.DamageTakenPercentage, player, server); e.LessFromBosses = V(ConditionEffect.ReducedDamageFromBosses, player, server);
            e.AllDamage = V(ConditionEffect.AllDamage, player, server); e.MeleeDamagePhysical = V(ConditionEffect.PhysicalMeleeDamage, player, server); e.MeleeDamage = V(ConditionEffect.MeleeDamage, player, server);
            e.RangeDamagePhysical = V(ConditionEffect.PhysicalRangeDamage, player, server); e.RangeDamage = V(ConditionEffect.RangeDamage, player, server);
            e.MeleeAttackSpeed = V(ConditionEffect.MeleeAttackSpeed, player, server); e.RangeAttackSpeed = V(ConditionEffect.RangeAttackSpeed, player, server);
            e.AttackSpeed = V(ConditionEffect.AttackSpeed, player, server); e.MiningSpeed = V(ConditionEffect.MiningSpeed, player, server);
            e.BossDamagePct = V(ConditionEffect.DamagePercentageAgainstBosses, player, server);
            e.Read = true;
        }
        catch { e = new CombatMyEffects(); }
        _me[id] = (now, e);
        return e;
    }
    private static int V(ConditionEffect c, Entity p, World w) => EntityUtility.GetConditionEffectValue(c, p, w);

    // One enemy's facts as the rules see them. Ok = false when something could not be read (the line says so).
    // ⑥r 검수 1 차단 1: seenMax ≥ 0 — that enemy's own largest hit seen (run.SeenBy) instead of the 1:1 target's st.OneHitSeen
    public static CombatFightFacts Of(World server, Entity player, AICombatSense.Foe foe, AICombatSense.Reads sense, CombatScriptState st, float now, int seenMax = -1)
    {
        var P = CombatScriptParams.Default;
        var f = new CombatFightFacts { Foe = foe != null ? foe.Name : "", FoeId = foe != null ? foe.E.Index : -1, MyHp = sense.Hp, HitsToKill = int.MaxValue, HitsICanTake = int.MaxValue, AvoidWhy = "" };
        if (foe == null) return f;
        try
        {
            var em = server.EntityManager; var k = foe.Kind;
            f.FoeHp = foe.Hp; f.Boss = k.Boss;
            f.Taken = ReckonTaken(server, player, foe, st, now, seenMax, out f.MyMaxHp);
            var me = MyEffects(server, player, now);
            // the fight's weapon: the slot picked when it was taken (2b: AICombatDecide.PickWeapon — a weapon or a damaging tool, maybe still in the bag)
            ObjectID wid = ObjectID.None; int wvar = 0;
            // 원거리 R1: the weapon the body holds now (the ranged one while it shoots: its shot is the swing the rows count)
            int ws = st.WeaponSlot;
            if (ws >= 0 && em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                if (ws < buf.Length) { wid = buf[ws].objectID; wvar = buf[ws].variation; if (wid != ObjectID.None) f.WeaponBroken = PlayerController.ItemIsBroken(buf[ws].objectData); }
            }
            bool bare = st != null && st.BareHand && !st.Ranged && ws >= 0 && ws == st.MeleeSlot;
            if (bare) { f.HasWeapon = true; f.WeaponBroken = false; }
            else f.HasWeapon = wid != ObjectID.None;
            if (f.WeaponBroken) f.OtherWeapon = st.Ranged ? st.MeleeSlot >= 0 || AICombatArms.Spare(server, player, -1) || AICombatArms.PickRangedQuiet(server, player, ws) >= 0 : AICombatArms.Spare(server, player, st.MeleeSlot);   // 2b: another melee candidate, hotbar or bag (the body swaps to it first: S/AICombatScriptSkill.Kit.cs)
            // 2d-1a (제안 14): the charge body's kind is counted at its window value (st.MyHitSum holds its window hits only)
            bool useMeleeSeen = !st.Ranged && ws >= 0 && ws == st.MeleeSlot && st.MyHitN > 0 && st.MyHitTarget == AIBrain.EntityKey(foe.E)
                && (bare
                    ? string.Equals(st.MyHitWeaponId, "BareHand", StringComparison.Ordinal) && st.MyHitWeaponVar == 0
                    : wid != ObjectID.None && !f.WeaponBroken && string.Equals(st.MyHitWeaponId, wid.ToString(), StringComparison.Ordinal) && st.MyHitWeaponVar == wvar);
            var di = new CombatDealtIn { SeenSum = useMeleeSeen ? st.MyHitSum : 0, SeenN = useMeleeSeen ? st.MyHitN : 0, Me = me, CapWindow = AICombatCommit.HasCapWindow(foe.Id.ToString()) };
            if (bare)
            {
                di.HasStats = false;
                di.WeaponBase = AICombatArms.BareHandBaseDamage;
            }
            else if (wid != ObjectID.None)
            {
                di.HasStats = AIVitals.HitStats(AIVitals.HitKey(wid, f.WeaponBroken), out di.StatsPerHit, out _);
                if (!f.WeaponBroken && AIVitals.WeaponData(server, wid, out int wd, out _, wvar)) di.WeaponBase = wd;   // a broken weapon's cut damage is not reckoned
            }
            if (em.Exists(foe.E) && em.HasComponent<DamageReductionCD>(foe.E)) { var dr = em.GetComponentData<DamageReductionCD>(foe.E); di.HasReduction = true; di.Reduction = dr.reduction; di.MaxPerHit = dr.maxDamagePerHit; di.MinPerHit = dr.minDamagePerHit; }
            f.Dealt = AICombatFacts.PerSwing(di);
            f.HitsToKill = AICombatFacts.HitsToKill(f.FoeHp, f.Dealt.PerSwingLow);   // the spread's low end (검수 S4)
            // 원거리 R2 (4.6): with both weapons the swings left are the smaller of the two (the other one by its record damage)
            int other = st.Ranged ? st.MeleeSlot : st.RangedSlot;
            if (!st.RangedKiteOnly && other >= 0 && st.MeleeSlot >= 0 && st.RangedSlot >= 0 && em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var ob = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                if (st.Ranged && st.BareHand)
                {
                    var odi = di; odi.SeenSum = 0; odi.SeenN = 0; odi.HasStats = false; odi.WeaponBase = AICombatArms.BareHandBaseDamage;
                    var odl = AICombatFacts.PerSwing(odi);
                    if (!odl.NoDamage) f.HitsToKill = Math.Min(f.HitsToKill, AICombatFacts.HitsToKill(f.FoeHp, odl.PerSwingLow));
                    if (st.BaseFight && !odl.NoDamage) f.Dealt.NoDamage = false;
                }
                else if (other < ob.Length && ob[other].objectID != ObjectID.None && !PlayerController.ItemIsBroken(ob[other].objectData) && AIVitals.WeaponData(server, ob[other].objectID, out int od, out _, ob[other].variation))
                {
                    var odi = di; odi.SeenSum = 0; odi.SeenN = 0; odi.WeaponBase = od; odi.HasStats = AIVitals.HitStats(AIVitals.HitKey(ob[other].objectID, false), out odi.StatsPerHit, out _);
                    var odl = AICombatFacts.PerSwing(odi);
                    if (!odl.NoDamage) f.HitsToKill = Math.Min(f.HitsToKill, AICombatFacts.HitsToKill(f.FoeHp, odl.PerSwingLow));
                    if (st.BaseFight && !odl.NoDamage) f.Dealt.NoDamage = false;
                }
            }
            f.HitsICanTake = AICombatFacts.HitsICanTake(f.MyHp, f.Taken.OneHit);
            f.Avoid = AICombatFacts.AvoidableForKind(k.Melee, k.Reach, foe.Zone, k.Anticipation, k.CooldownMin, P.SwingSeconds, k.JumpP, k.CommitP, P, out f.AvoidWhy);
            f.Ok = true;
        }
        catch (Exception e) { NoteReckonError(now, e); }
        return f;
    }

    // One enemy's one hit on me alone, as Of reckons it. Ok = false when something could not be read.
    public static (bool Ok, CombatHitTaken Taken) TakenOf(World server, Entity player, AICombatSense.Foe foe, CombatScriptState st, float now, int seenMax = -1)
    {
        try { return (true, ReckonTaken(server, player, foe, st, now, seenMax, out _)); }
        catch (Exception e) { NoteReckonError(now, e); return (false, default); }
    }
    private static CombatHitTaken ReckonTaken(World server, Entity player, AICombatSense.Foe foe, CombatScriptState st, float now, int seenMax, out int myMaxHp)
    {
        var em = server.EntityManager;
        myMaxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
        return AICombatFacts.Taken(TakenIn(server, player, foe, MyEffects(server, player, now), myMaxHp, seenMax >= 0 ? seenMax : st.OneHitSeen, st.WeaponSlot, now), CombatScriptParams.Default);
    }
    private static void NoteReckonError(float now, Exception e)
    {
        if (now - _errAt < 30f) return;
        _errAt = now;
        AIPlayerSpikeMod.LogError("combat script: the damage reckoning could not read the game (the rules see unknown; this line at most every 30 s)", e);
    }

    // P1a (전투 전종 설계 3.5.1-2): one enemy's one-hit inputs — the field, the kind's record damage (the largest of its attacks that
    // hit a player), the charge body's window, the enemy's level, the known kinds near, my weapon's level (the slot's, else the
    // hotbar's best melee arm)
    public static CombatTakenIn TakenIn(World server, Entity player, AICombatSense.Foe foe, in CombatMyEffects me, int myMaxHp, int seenMax, int slot, float now)
    {
        var k = foe.Kind;
        return new CombatTakenIn
        {
            Field = k.MeleeDamage, Data = k.DataDamage, KindData = k.OneHitData, KindDataKind = k.OneHitKind, CapWindow = AICombatCommit.HasCapWindow(foe.Id.ToString()), RangedKind = k.Range || k.RangeMax > 0f, DotSeen = AICombatSense.Cur.DotSeen,   // e96808fd 실기 결함 1; ace247e3: the burn seen
            Level = foe.Level, NearData = AICombatSense.NearData(now, CombatScriptParams.Default), MyGearLevel = AICombatArms.GearLevel(server, player, slot),
            Boss = k.Boss, Me = me, MyMaxHp = myMaxHp, SeenMax = seenMax, BurnShot = k.BurnShot,
        };
    }

    // ---- P1a (3.5.1-1 · 3): the leave check of a fight the script does not hold — the light one every LeaveCheckSeconds (the
    // sense's reads: `mine` = the enemies the sense reads as targeting me) and the heavy observation's (`mine` = those read
    // afresh). The worst one hit of them (not summed), my health, and — only when one hit can down me — the target's swings left
    // by a read-only weapon pick (nothing moved). seenOf: the largest hit of that enemy seen in this fight (0 none).
    // ⑥r 검수 1 사소 4: sumAll — the swings left summed over all of mine (R1's Σ; the engage of a ⑥r take), else the nearest one's
    public static CombatLeaveFacts LeaveCheck(World server, Entity player, AICombatSense.Reads sense, IList<AICombatSense.Foe> mine, Func<int, int> seenOf, float now, bool sumAll = false)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        var r = new CombatLeaveFacts { Hp = sense.Hp, HitsICanTake = int.MaxValue, HitsToKill = int.MaxValue, TargetId = -1, WorstId = -1, MaxHpHitsICanTake = int.MaxValue, Call = CombatCall.None, Threats = mine != null ? mine.Count : 0 };
        if (mine == null || mine.Count == 0) return r;
        try
        {
            var em = server.EntityManager;
            int maxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
            var me = MyEffects(server, player, now);
            var hits = new List<int>(mine.Count); var takens = new List<CombatHitTaken>(mine.Count);
            foreach (var f in mine)
            {
                var t = AICombatFacts.Taken(TakenIn(server, player, f, me, maxHp, seenOf != null ? seenOf(f.E.Index) : 0, -1, now), P);
                takens.Add(t); hits.Add(t.OneHit);
            }
            int w = AICombatDecide.WorstIndex(hits);
            if (w < 0) return r;
            r.Worst = mine[w].Name; r.WorstId = mine[w].E.Index; r.OneHit = hits[w]; r.Src = AICombatFacts.SrcWord(takens[w]);
            r.WorstIsBoss = mine[w].Kind != null && mine[w].Kind.Boss;
            r.MaxHpHitsICanTake = maxHp > 0 && r.OneHit > 0 ? AICombatFacts.HitsICanTake(maxHp, r.OneHit) : int.MaxValue;
            r.HitsICanTake = AICombatFacts.HitsICanTake(sense.Hp, r.OneHit);
            if (P.Retreat.HitsFleeOff || r.HitsICanTake > P.OneHitDown) return r;   // the swings left are counted only when they can matter
            AICombatSense.Foe target = null;
            foreach (var f in mine) if (target == null || f.Dist < target.Dist) target = f;
            r.TargetId = target.E.Index;
            var arms = AICombatArms.Read(server, player, null);
            int targetHits = AICombatDecide.PeekHitsToKill(arms, target.Hp, me, AICombatArms.ReductionOf(server, target), P, out _, AIGearSets.WeaponNow);
            int sumHits = targetHits;
            if (mine.Count > 1)
            {
                var all = new List<int>(mine.Count);
                foreach (var m in mine) all.Add(AICombatDecide.PeekHitsToKill(arms, m.Hp, me, AICombatArms.ReductionOf(server, m), P, out _, AIGearSets.WeaponNow));
                sumHits = AICombatFacts.SumHitsToKill(all);
            }
            r.HitsToKill = sumAll && mine.Count > 1 ? sumHits : targetHits;
            bool imminentHit = IsImminentHit(player, target, sense, now, P);
            bool rangedKiteSafe = false;
            if (mine.Count == 1 && !r.WorstIsBoss && target.Kind != null)
            {
                int rSlot = AICombatArms.PickRangedQuiet(server, player, -1);
                if (rSlot >= 0)
                {
                    bool foeRanged = target.Kind.IsRanged;
                    var avoid = AICombatFacts.AvoidableForKind(target.Kind.Melee, target.Kind.Reach, target.Zone, target.Kind.Anticipation, target.Kind.CooldownMin, P.SwingSeconds, target.Kind.JumpP, target.Kind.CommitP, P, out _);
                    bool isCharger = CombatScriptSkill.CommitKind(target);
                    AICombatSense.Ground(server, player, sense, now);
                    bool lineOpen = CombatScriptSkill.FireLineOf(server, player, sense, target, new FireMemory(), now).Open;
                    bool rNoDmg = RangedSlotNoDamage(server, player, target, null, rSlot, now);
                    rangedKiteSafe = AICombatDecide.RangedOneHitCanStart(
                        true, rNoDmg, false, foeRanged, avoid, lineOpen,
                        target.Dist, P.ShootMaxTiles, target.Zone, isCharger,
                        1, AIBrain.CombatScriptRecoveryWait, P);
                }
            }
            r.Call = AICombatDecide.HeldLeave(r.HitsICanTake, targetHits, Math.Max(1, mine.Count), mine.Count > 1, sumHits, imminentHit, rangedKiteSafe, P);
            r.Leave = AICombatDecide.Acts(r.Call, P);
        }
        catch (Exception e)
        {
            if (now - _errAt >= 30f) { _errAt = now; AIPlayerSpikeMod.LogError("combat script: the leave check could not read the game (no leave; this line at most every 30 s)", e); }
        }
        return r;
    }

    static string Key(string q, CombatScriptState st) => AICombatDecide.RecordKey(q, st.HeldId, st.FightN);

    // Closes any open combat.engage record before starting a new engage stretch within the same fight.
    public static void CloseOpenEngage(CombatScriptState st, AICombatSense.Reads sense, CombatEpisode ep = null)
    {
        if (st == null || !st.EngageNoted) return;
        bool taken = st.TookAt >= 0f;
        bool fled = AICombatFlee.StretchFled(taken, ep, st.FightN);
        bool escaped = AICombatFlee.StretchEscaped(taken, ep, st.FightN);
        bool released = AICombatDecide.OutcomeReleased(taken, st.Released, st.ReleaseWhy, st.EndedByEscape, escaped, st.EscapeWhy, st.EmergencyStopped || st.HadEmergencyStop, st.EmergencyStopWhy, out string rwhy);
        int hpNow = sense != null ? sense.Hp : Math.Max(0, st.HpAtFight);
        int hitsNow = sense != null ? sense.Measure.HitsCounted : st.EngageHits0;
        if (!AICombatDecide.CloseEngageStretch(st, closingPrior: true, taken, -1f, st.FightSeenAt, hpNow, hitsNow, downed: false, fled, escaped, released, rwhy, out string key, out string outcomeJson)) return;
        try { AIYesNo.Note(AIAgent.Cur, key, outcomeJson); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the outcome note failed", e); }
    }

    // Records a combat.engage decision for mate-guard takeovers.
    public static void NoteGuardEngage(World server, Entity player, float now, CombatScriptState st, Entity held, CombatEpisode ep = null, string rule = "guard-help")
    {
        if (AICombatSwitch.Measure) return;
        var sense = AICombatSense.Cur;
        CloseOpenEngage(st, sense, ep);
        sense.By.TryGetValue(held, out var foe);
        var f = Of(server, player, foe, sense, st, now);
        string r = string.IsNullOrEmpty(rule) ? "guard-help" : rule;
        var call = new CombatCall { Decided = true, Fight = true, Rule = r, Why = "동료 보호 교전" };
        AICombatDecide.BeginEngageStretch(st, now, sense.Hp, sense.Measure.HitsCounted, r + ":fight", "");
        AIYesNo.NoteCode(AIAgent.Cur, st.EngageNoteKey, "combat.engage", AICombatFacts.FactsJson(f, call, false, st.FightN), true);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT engage fight=#{st.FightN} e={st.HeldId} {f.Foe} rule={r} call=fight why='{call.Why}' {(f.Ok ? AICombatFacts.Text(f) : "facts: not read")}");
    }

    // Records a combat.engage decision for leave takeovers (boss or one-hit-down).
    public static void NoteLeaveEngage(World server, Entity player, float now, CombatScriptState st, Entity held, string rule, bool boss, string why, CombatEpisode ep = null)
    {
        if (AICombatSwitch.Measure) return;
        var sense = AICombatSense.Cur;
        CloseOpenEngage(st, sense, ep);
        sense.By.TryGetValue(held, out var foe);
        var f = Of(server, player, foe, sense, st, now);
        var call = new CombatCall { Decided = true, Fight = false, Health = !boss, Rule = boss ? "boss" : "one-hit-down", Why = why ?? "" };
        string lr = rule ?? "";
        st.LeaveRule = lr;
        AICombatDecide.BeginEngageStretch(st, now, sense.Hp, sense.Measure.HitsCounted, lr, lr);
        AIYesNo.NoteCode(AIAgent.Cur, st.EngageNoteKey, "combat.engage", AICombatFacts.FactsJson(f, call, true, st.FightN), false);
    }

    // ---- design 3.1 '달아날 수 없음' (2a-2), the part the rules can read at once: held (15 s once true — ① no place to run,
    // found when a flight is tried, S/AICombatFlee.cs; ③ no gain while running), or ② a threat that targets me within 3
    // tiles whose chase speed (the game facts') is at least my walk — latched here when it is seen.
    public static bool CannotFleeNow(AICombatSense.Reads sense, CombatScriptState st, float now, bool quiet = false)
    {
        var P = CombatScriptParams.Default;
        if (st.CannotFlee(now)) return true;
        var held = AIBrain.CombatScriptHeld;   // the fight's enemy targets me (the observation read it afresh; the sense's value is 0.2 s old)
        foreach (var f in sense.Foes)
            if (f.Kind != null && AICombatFlee.FastNear(f.Dist, f.TargetsMe || f.E == held, f.Kind.Chase, P))
            {
                st.LatchCannotFlee($"② {f.Name} {f.Dist:F1}칸, 쫓는 속도 {f.Kind.Chase:F1} ≥ 내 걷기 {P.Walk:F1}", now, P, sense.Me.x, sense.Me.z, CannotFleeKind.FastChaser);
                if (!quiet) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee fight=#{st.FightN} why='{st.CannotFleeWhy}' held {P.CannotFleeHoldSeconds:F0}s");
                return true;
            }
        return false;
    }

    // Re-probes a same-fight general cannot-flee latch; under <=2-hit danger keeps the latch until EscapeRule confirms leave.
    public static void TryReopenCannotFlee(World server, Entity player, AICombatSense.Reads sense, CombatScriptState st, AICombatSense.Foe fallback, float now, int worstHits, out bool dangerReopened)
    {
        dangerReopened = false;
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        if (sense == null || st == null || st.BaseFight) return;
        bool danger = !P.Retreat.HitsFleeOff && worstHits != int.MaxValue && worstHits <= P.EscapeMaxHitsToLeave;
        if (danger)
        {
            if (!st.CanProbeDangerFleeReopen(sense.Me.x, sense.Me.z, now, P)) return;
            st.NoteDangerFleeProbe(sense.Me.x, sense.Me.z, now, P);
            var held = AIBrain.CombatScriptHeld;
            foreach (var f in sense.Foes)
                if (f.Kind != null && AICombatFlee.FastNear(f.Dist, f.TargetsMe || f.E == held, f.Kind.Chase, P))
                {
                    st.CannotFleeRetryTries++;
                    return;
                }
            var plan = CombatScriptSkill.PlanFlight(server, player, sense, CombatScriptSkill.Chaser(sense, held, fallback), st.FightN, now, false, false, requireExit: true);
            if (plan != null && plan.Ok)
            {
                st.FleePlanned = plan;
                dangerReopened = true;
            }
            else
            {
                st.CannotFleeRetryTries++;
            }
            return;
        }
        if (!st.CanProbeCannotFleeReopen(sense.Me.x, sense.Me.z, now, P)) return;
        st.NoteCannotFleeProbe(now);
        var heldN = AIBrain.CombatScriptHeld;
        foreach (var f in sense.Foes)
            if (f.Kind != null && AICombatFlee.FastNear(f.Dist, f.TargetsMe || f.E == heldN, f.Kind.Chase, P))
                return;
        bool reqExit = st.CannotFleeCount > 0;
        var planN = CombatScriptSkill.PlanFlight(server, player, sense, CombatScriptSkill.Chaser(sense, heldN, fallback), st.FightN, now, false, false, requireExit: reqExit);
        if (planN != null && planN.Ok)
        {
            st.ClearCannotFlee();
            st.FleePlanned = planN;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee reopened fight=#{st.FightN} at=({sense.Me.x:F1},{sense.Me.z:F1}) via={planN.Kind}:'{planN.Label}' requireExit={(reqExit ? 1 : 0)}");
        }
    }

    // ---- '달아날 수 없음' ④: a threat that targets me (not a boss) whose record has a shot, within its reach, whose flight cost
    // (AICombatFlee.RangedPursuitCost: its chase, reach, give-up time and shots against my flight's pace, × its one hit on me) is at least
    // my health — latched for that chaser (held CannotFleeHoldSeconds while it is read, targets me and is still a fast chaser at my walk now:
    // AICombatFlee.PursuitHolds; else cleared and reckoned again). The health leave alone reads it (EngageRule / EscapeRule stay; the hook's
    // leave of a fight it does not hold); the 'cannot flee' latch the other flights read (CannotFleeNow) is not set. seenOf: each enemy's own
    // largest hit seen (0 none: the reckoned one)
    public static bool PursuedNow(World server, Entity player, AICombatSense.Reads sense, CombatScriptState st, float now, Func<int, int> seenOf = null, bool quiet = false)
    {
        var P = CombatScriptParams.Default;
        var held = AIBrain.CombatScriptHeld;
        int targetingMe = 0;
        foreach (var f in sense.Foes) if (f.Hp > 0 && (f.TargetsMe || f.E == held)) targetingMe++;
        if (st.Pursued(now))
        {
            AICombatSense.Foe pf = null;
            foreach (var f in sense.Foes) if (f.E.Index == st.PursuedFoe && f.E.Version == st.PursuedFoeVer) { pf = f; break; }
            if (AICombatFlee.PursuitHolds(true, pf != null, pf != null && (pf.TargetsMe || pf.E == held), pf != null && pf.Kind != null ? pf.Kind.Chase : -1f, P.Walk * sense.MySlow, P, pf != null ? pf.Dist : 0f, targetingMe)) return true;
            string releaseWhy = pf == null ? "the chaser is gone"
                : !(pf.TargetsMe || pf.E == held) ? "the chaser does not target me"
                : targetingMe > P.PursuitMaxThreats ? $"multiple threats ({targetingMe})"
                : pf.Dist >= P.PursuitFreeDist ? $"chaser distance opened ({pf.Dist:F1} >= {P.PursuitFreeDist:F1})"
                : "the chaser is no longer faster than my walk allows";
            if (!quiet) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee fight=#{st.FightN} e={st.PursuedFoe} ④ released — {releaseWhy} (was '{st.PursuedWhy}')");
            st.ClearPursued();
        }
        if (targetingMe > P.PursuitMaxThreats) return false;
        CombatMyEffects me = default; int maxHp = -1;
        try
        {
            foreach (var f in sense.Foes)
            {
                var k = f.Kind;
                if (k == null || k.Boss || k.RangeP == null || k.RangeMax <= 0f || f.Dist > k.RangeMax || !(f.TargetsMe || f.E == held)) continue;
                if (maxHp < 0) { me = MyEffects(server, player, now); var em = server.EntityManager; maxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0; }
                int oneHit = AICombatFacts.Taken(TakenIn(server, player, f, me, maxHp, seenOf != null ? seenOf(f.E.Index) : 0, -1, now), P).OneHit;
                var c = AICombatFlee.RangedPursuitCost(AICombatFlee.PursuitIn(f.Dist, P.Walk * sense.MySlow, k.Chase, k.RangeMax, k.ChaseGiveUpMax, k.ChaseNeverGivesUp, k.RangeP, oneHit, targetingMe), P);
                if (!AICombatFlee.Pursued(c, sense.Hp)) continue;
                st.LatchPursued($"④ {f.Name} {f.Dist:F1}칸(쫓기 {k.Chase:0.#}, 사거리 {k.RangeMax:0.#}): {AICombatFlee.PursuitText(c, oneHit, sense.Hp, P)}", f.E.Index, f.E.Version, now, P);
                if (!quiet) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee fight=#{st.FightN} e={f.E.Index} why='{st.PursuedWhy}' — a health leave stays (held {P.CannotFleeHoldSeconds:F0}s; other flights as ever)");
                return true;
            }
        }
        catch (Exception e)
        {
            if (now - _errAt >= 30f) { _errAt = now; AIPlayerSpikeMod.LogError("combat script: the ranged chaser's flight cost could not read the game (not judged; this line at most every 30 s)", e); }
        }
        return false;
    }

    // Evaluates whether to enter mate-guard help against a foe targeting the host or an ally.
    public static bool EvaluateGuardHelp(World server, Entity player, Entity foe, ObjectID id, float3 pos, float dist, EnemyReach reach, float now, bool recoveryWait, out CombatGuardEval eval)
        => EvaluateGuardHelp(server, player, foe, id, pos, dist, reach, now, recoveryWait, out eval, recheckWhileGuarding: false);

    // Evaluates mate-guard entry (or mid-guard breach re-authorization when recheckWhileGuarding is true).
    public static bool EvaluateGuardHelp(World server, Entity player, Entity foe, ObjectID id, float3 pos, float dist, EnemyReach reach, float now, bool recoveryWait, out CombatGuardEval eval, bool recheckWhileGuarding)
    {
        eval = new CombatGuardEval { ArmSlot = -1, HitsICanTake = int.MaxValue, MaxHpHitsICanTake = int.MaxValue, Why = "" };
        var P = CombatScriptParams.Default;
        var GP = GuardBreachParams.Default;
        try
        {
            var em = server.EntityManager;
            if (foe == Entity.Null || !em.Exists(foe)) { eval.Why = "대상 없음"; return false; }
            var foeKey = AIBrain.EntityKey(foe);
            if (!recheckWhileGuarding && (AIBrain.CombatScriptGuardBreachCooldowns.IsFoeBlocked(foeKey, now) || AIBrain.CombatScriptGuardBreachCooldowns.IsApproachHeld(foeKey, now)))
            {
                eval.Why = AIBrain.CombatScriptGuardBreachCooldowns.IsApproachHeld(foeKey, now) ? "동료 돕기 우회 실패 보류 중" : "동료 돕기 접근 쿨다운 중";
                return false;
            }
            var sense = AICombatSense.Cur;
            AICombatSense.Foe sf = null;
            if (sense != null) sense.By.TryGetValue(foe, out sf);
            if (sf == null)
            {
                sf = new AICombatSense.Foe
                {
                    E = foe, Id = id, Name = id.ToString(), Pos = pos, Dist = dist,
                    Kind = AICombatSense.KindOf(em, foe, id),
                    Hp = em.HasComponent<HealthCD>(foe) ? em.GetComponentData<HealthCD>(foe).health : 0,
                };
                if (em.HasComponent<LevelCD>(foe)) sf.Level = em.GetComponentData<LevelCD>(foe).level;
            }
            bool boss = (sf.Kind != null && sf.Kind.Boss) || AICombatSense.IsBossEntity(em, foe, id);
            bool inBase = !boss && (AIWayLayer.Memory.InBase(pos.x, pos.z) || AIBrain.CombatScriptIsBaseFoe(foe));
            int myHp = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : (sense != null ? sense.Hp : 0);
            int myMaxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
            float hpRatio = myMaxHp > 0 && myHp > 0 ? myHp / (float)myMaxHp : 0f;
            var me = MyEffects(server, player, now);
            var red = AICombatArms.ReductionOf(server, sf);

            int meleeSlot = -1, meleePerSwing = 0;
            int rangedSlot = -1, rangedPerSwing = 0;
            bool meleeBareHand = false, bareNoDamage = false;
            if (!boss)
            {
                var arms = AICombatArms.Read(server, player, null);
                int k = AICombatDecide.PickWeapon(arms, sf.Hp, me, red, P, out _, AIGearSets.WeaponNow);
                if (k >= 0)
                {
                    var d = AICombatDecide.ArmSwing(arms[k], me, red);
                    if (!d.NoDamage && d.PerSwingLow > 0)
                    {
                        meleeSlot = arms[k].Slot;
                        meleePerSwing = d.PerSwingLow;
                    }
                }
                if (dist <= P.ShootMaxTiles && sense != null)
                {
                    if (now - sense.Now > 0.5f) sense.Me = AIBody.Pos(server, player);
                    AICombatSense.Ground(server, player, sense, now);
                    if (CombatScriptSkill.FireLineOf(server, player, sense, sf, null, now).Open)
                    {
                        int rslot = AICombatArms.PickRangedQuiet(server, player, -1);
                        if (rslot >= 0 && em.HasBuffer<ContainedObjectsBuffer>(player))
                        {
                            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                            if (rslot < buf.Length && buf[rslot].objectID != ObjectID.None && !PlayerController.ItemIsBroken(buf[rslot].objectData))
                            {
                                var di = red;
                                di.Me = me;
                                di.HasStats = AIVitals.HitStats(AIVitals.HitKey(buf[rslot].objectID, false), out di.StatsPerHit, out _);
                                if (AIVitals.WeaponData(server, buf[rslot].objectID, out int wd, out _, buf[rslot].variation)) di.WeaponBase = wd;
                                var rd = AICombatFacts.PerSwing(di);
                                if (!rd.NoDamage && rd.PerSwingLow > 0)
                                {
                                    rangedSlot = rslot;
                                    rangedPerSwing = rd.PerSwingLow;
                                }
                            }
                        }
                    }
                }
                if (meleeSlot < 0 && rangedSlot < 0 && inBase)
                {
                    var bdi = red;
                    bdi.Me = me;
                    bdi.WeaponBase = AICombatArms.BareHandBaseDamage;
                    var bd = AICombatFacts.PerSwing(bdi);
                    if (!bd.NoDamage && bd.PerSwingLow > 0)
                    {
                        int bslot = AICombatArms.PeekBareHand(server, player, rangedSlot);
                        if (bslot >= 0)
                        {
                            meleeSlot = bslot;
                            meleePerSwing = bd.PerSwingLow;
                            meleeBareHand = true;
                        }
                    }
                    else
                    {
                        bareNoDamage = true;
                    }
                }
            }

            int seen = AIBrain.CombatScriptSeen(foe.Index);
            int meleeOneHit = 0, meleeHict = 0, meleeMaxHict = int.MaxValue;
            int rangedOneHit = 0, rangedHict = 0, rangedMaxHict = int.MaxValue;
            bool meleePreOk = !boss && meleeSlot >= 0;
            bool rangedPreOk = !boss && rangedSlot >= 0;
            bool rangedKiteOk = false;
            if (rangedPreOk && !recoveryWait && sf.Kind != null)
            {
                float zone = sf.Zone > 0f ? sf.Zone : P.FoeReachFallback;
                var avoid = AICombatFacts.AvoidableForKind(sf.Kind.Melee, sf.Kind.Reach, zone, sf.Kind.Anticipation, sf.Kind.CooldownMin, P.SwingSeconds, sf.Kind.JumpP, sf.Kind.CommitP, P, out _);
                bool foeRanged = sf.Kind.IsRanged;
                bool isCharger = CombatScriptSkill.CommitKind(sf);
                int activeThreats = 1;
                if (sense != null && sense.By != null)
                {
                    foreach (var kv in sense.By)
                    {
                        var other = kv.Value;
                        if (other == null || other.E == foe || other.Hp <= 0 || other.Blocked) continue;
                        if (other.Dist <= P.ShootMaxTiles + 2f) activeThreats++;
                    }
                }
                rangedKiteOk = AICombatDecide.RangedOneHitCanStart(
                    hasRangedArm: true, rangedNoDamage: false, boss: boss, foeRanged: foeRanged,
                    avoid: avoid, lineOpen: true, dist: dist, shootMax: P.ShootMaxTiles, zone: zone,
                    isCharger: isCharger, threatsTargetingMe: activeThreats, recoveryWait: recoveryWait, P: P);
            }
            float3 mePos = AIBody.Pos(server, player);
            string preRejectWhy = boss ? "보스" : (bareNoDamage && rangedSlot < 0) ? "맨손 피해 0" : "양수 피해 무기 없음";
            if (!recheckWhileGuarding)
            {
                if (meleePreOk)
                {
                    meleeOneHit = AICombatFacts.Taken(TakenIn(server, player, sf, me, myMaxHp, seen, meleeSlot, now), P).OneHit;
                    meleeHict = AICombatFacts.HitsICanTake(myHp, meleeOneHit);
                    meleeMaxHict = myMaxHp > 0 ? AICombatFacts.HitsICanTake(myMaxHp, meleeOneHit) : int.MaxValue;
                    var mCall = AICombatDecide.GuardRule(new CombatEngageFacts
                    {
                        HasWeapon = true, Boss = false, NoDamage = false,
                        HitsICanTake = meleeHict, MaxHpHitsICanTake = meleeMaxHict,
                        HpRatio = hpRatio, OnlyOthers = true, RecoveryWait = recoveryWait,
                        BaseFight = inBase,
                        BossRetreatDisengage = !boss && !inBase && AIBrain.CombatScriptInBossRetreatDisengage(mePos.x, mePos.z, now),
                    }, P);
                    if (!mCall.Decided || !mCall.Fight) { meleePreOk = false; preRejectWhy = mCall.Why; }
                }
                if (rangedPreOk)
                {
                    if (rangedSlot == meleeSlot && meleeSlot >= 0 && !rangedKiteOk)
                    {
                        rangedOneHit = meleeOneHit; rangedHict = meleeHict; rangedMaxHict = meleeMaxHict;
                        rangedPreOk = meleePreOk;
                    }
                    else
                    {
                        rangedOneHit = AICombatFacts.Taken(TakenIn(server, player, sf, me, myMaxHp, seen, rangedSlot, now), P).OneHit;
                        rangedHict = AICombatFacts.HitsICanTake(myHp, rangedOneHit);
                        rangedMaxHict = myMaxHp > 0 ? AICombatFacts.HitsICanTake(myMaxHp, rangedOneHit) : int.MaxValue;
                        var rCall = AICombatDecide.GuardRule(new CombatEngageFacts
                        {
                            HasWeapon = true, Boss = false, NoDamage = false,
                            HitsICanTake = rangedHict, MaxHpHitsICanTake = rangedMaxHict,
                            HpRatio = hpRatio, OnlyOthers = true, RecoveryWait = recoveryWait,
                            RangedKiteOk = rangedKiteOk, BaseFight = inBase,
                            BossRetreatDisengage = !boss && !inBase && AIBrain.CombatScriptInBossRetreatDisengage(mePos.x, mePos.z, now),
                        }, P);
                        if (!rCall.Decided || !rCall.Fight) { rangedPreOk = false; if (meleeSlot < 0) preRejectWhy = rCall.Why; }
                    }
                }
                if (!meleePreOk && !rangedPreOk)
                {
                    eval = new CombatGuardEval
                    {
                        Allow = false,
                        ArmSlot = -1,
                        HitsICanTake = meleeSlot >= 0 ? meleeHict : rangedHict,
                        MaxHpHitsICanTake = meleeSlot >= 0 ? meleeMaxHict : rangedMaxHict,
                        Why = preRejectWhy,
                    };
                    return false;
                }
            }

            int armSlot = -1; bool useRanged = false; int perSwing = 0;
            GuardBreachPlan breachPlan = null;
            bool meleeFastOpen = false;
            if (!boss && meleeSlot >= 0 && meleePreOk)
            {
                int2 meTile = AIEdge.StandTile(server, mePos);
                int2 foeTile = AIEdge.EnemyTile(server, pos);
                int manhattan = math.abs(meTile.x - foeTile.x) + math.abs(meTile.y - foeTile.y);
                if (reach.kind == ReachKind.Open)
                {
                    if (!recheckWhileGuarding && AIGuardBreach.ShouldUseFastPath(reach.kind, true, reach.steps, manhattan, GP))
                    {
                        // Fast direct open path uses the ordinary Fight body directly (no breach executor overhead or 10s approach cap).
                        meleeFastOpen = true;
                        breachPlan = null;
                    }
                    else
                    {
                        breachPlan = PlanGuardBreach(server, player, mePos, meTile, foeTile, reach, meleeSlot, rangedSlot, now, recheckWhileGuarding);
                    }
                }
                else
                {
                    breachPlan = PlanGuardBreach(server, player, mePos, meTile, foeTile, reach, meleeSlot, rangedSlot, now, recheckWhileGuarding);
                }
                if (meleeFastOpen || (breachPlan != null && breachPlan.Kind != GuardWayKind.None))
                {
                    armSlot = meleeSlot;
                    useRanged = false;
                    perSwing = meleePerSwing;
                    if (breachPlan != null && breachPlan.Kind == GuardWayKind.Open)
                    {
                        meleeFastOpen = true;
                        breachPlan = null;
                    }
                }
            }
            if (!boss && armSlot < 0 && rangedSlot >= 0 && rangedPreOk)
            {
                armSlot = rangedSlot;
                useRanged = true;
                perSwing = rangedPerSwing;
                breachPlan = null;
            }

            int oneHit, hict, maxHict;
            if (!recheckWhileGuarding && armSlot == meleeSlot && meleeSlot >= 0)
            {
                oneHit = meleeOneHit; hict = meleeHict; maxHict = meleeMaxHict;
            }
            else if (!recheckWhileGuarding && armSlot == rangedSlot && rangedSlot >= 0)
            {
                oneHit = rangedOneHit; hict = rangedHict; maxHict = rangedMaxHict;
            }
            else
            {
                oneHit = AICombatFacts.Taken(TakenIn(server, player, sf, me, myMaxHp, seen, armSlot, now), P).OneHit;
                hict = AICombatFacts.HitsICanTake(myHp, oneHit);
                maxHict = myMaxHp > 0 ? AICombatFacts.HitsICanTake(myMaxHp, oneHit) : int.MaxValue;
            }
            bool allow;
            bool rangedKiteOnly = false;
            string why;
            string rule = "";
            if (recheckWhileGuarding)
            {
                allow = !boss && armSlot >= 0 && perSwing > 0 && (useRanged || meleeFastOpen || (breachPlan != null && breachPlan.Kind != GuardWayKind.None));
                rangedKiteOnly = allow && useRanged && !inBase && hict != int.MaxValue && hict <= P.OneHitDown;
                rule = allow ? (inBase ? "guard-help-base" : "guard-help") : "";
                why = allow ? "동료 돕기 재허가 통과" : boss ? "보스" : "근접 진입·원거리 사선 불가";
            }
            else
            {
                var ef = new CombatEngageFacts
                {
                    HasWeapon = armSlot >= 0,
                    Boss = boss,
                    NoDamage = armSlot < 0 || perSwing <= 0,
                    HitsICanTake = hict,
                    MaxHpHitsICanTake = maxHict,
                    HpRatio = hpRatio,
                    OnlyOthers = true,
                    RecoveryWait = recoveryWait,
                    RangedKiteOk = useRanged && rangedKiteOk,
                    BaseFight = inBase,
                };
                var call = AICombatDecide.GuardRule(ef, P);
                allow = call.Decided && call.Fight;
                rangedKiteOnly = allow && useRanged && !inBase && call.Rule == "guard-help-ranged";
                rule = call.Rule ?? "";
                why = allow ? call.Why
                    : boss ? "보스"
                    : (bareNoDamage && armSlot < 0) ? "맨손 피해 0"
                    : armSlot < 0 ? (reach.kind == ReachKind.Open ? "양수 피해 무기 없음" : "근접 닫힘/원거리 사선·무기 없음")
                    : call.Why;
            }
            eval = new CombatGuardEval
            {
                Allow = allow,
                ArmSlot = armSlot,
                UseRanged = useRanged,
                RangedKiteOnly = rangedKiteOnly,
                BareHand = !useRanged && meleeBareHand,
                Rule = rule,
                PerSwing = perSwing,
                HitsICanTake = hict,
                MaxHpHitsICanTake = maxHict,
                BreachPlan = breachPlan,
                Why = why,
            };
            return eval.Allow;
        }
        catch (Exception e)
        {
            if (now - _errAt >= 30f) { _errAt = now; AIPlayerSpikeMod.LogError("combat script: guard help evaluation failed", e); }
            eval.Why = "평가 오류";
            return false;
        }
    }

    // Samples instant-potion inventory and combat-local ally-down counts only when active retreat policy requires them.
    internal static void SampleRetreatFightFacts(
        World server, Entity player, float3 mePos, int myHp, int myMaxHp, CombatScriptState st, CombatScriptParams P, float now, float allyRadius,
        out bool hasPotCount, out int potLeft, out bool hasReadyPot, out int downedAllies)
    {
        hasPotCount = false;
        potLeft = int.MaxValue;
        hasReadyPot = false;
        downedAllies = 0;
        var cp = P ?? CombatScriptParams.Default;
        float hpFrac = myMaxHp > 0 && myHp > 0 ? myHp / (float)myMaxHp : 0f;
        if (st != null)
        {
            st.FightHasHpFrac = myMaxHp > 0;
            st.FightHpFrac = hpFrac;
        }
        bool needPot = cp.Retreat.MinPotions >= 1 || (cp.Retreat.HasExplicitHpPct && cp.Retreat.HpPct > 0);
        if (needPot && myMaxHp > 0)
        {
            try
            {
                var foods = AICombatArms.Foods(server, player, myMaxHp, AICombatArms.HealEffectiveness(server, player));
                potLeft = AICombatBoss.CountInstantHealPotions(foods);
                hasPotCount = true;
                float potCd = AICombatArms.HealingPotionCooldownLeft(server, player);
                hasReadyPot = AICombatBoss.HasReadyInstantPotionAtHp(foods, myHp, myMaxHp, cp, potCd);
            }
            catch
            {
                hasPotCount = false;
                potLeft = int.MaxValue;
                hasReadyPot = false;
            }
        }
        if (cp.Retreat.AllyDown >= 1 && st != null)
            downedAllies = CombatScriptSkill.SampleDownedAllies(server, player, mePos, allyRadius, st.AllyDownTracker, st.FightN, now);
        if (st != null)
        {
            st.FightHasPotionCount = hasPotCount;
            st.FightInstantPotionsLeft = potLeft;
            st.FightHasReadyInstantPotion = hasReadyPot;
            st.FightDownedAllies = downedAllies;
        }
    }

    // Refreshes retreat facts for an active GuardOnly helper so GuardOnlyStep stays free of AIPlanner/ECS lookups.
    internal static void RefreshGuardFightFacts(World server, Entity player, CombatScriptState st, float now)
    {
        if (st == null || st.BaseFight) return;
        var P = st.ActiveParams ?? CombatScriptParams.Default;
        if (P.Retreat.IsEffectivelyDefault) return;
        try
        {
            var em = server.EntityManager;
            int myHp = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 0;
            int myMaxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
            float3 mePos = AIBody.Pos(server, player);
            SampleRetreatFightFacts(server, player, mePos, myHp, myMaxHp, st, P, now, 24f, out _, out _, out _, out _);
        }
        catch { }
    }

    // Policy-aware mate-guard entry wrapper used by AIBrain.CombatScript (keeps EvaluateGuardHelp verbatim for GuardRulesScene).
    public static bool EvaluateGuardHelpForAgent(World server, Entity player, Entity foe, ObjectID id, float3 pos, float dist, EnemyReach reach, float now, bool recoveryWait, CombatScriptState st, out CombatGuardEval eval)
    {
        bool ok = EvaluateGuardHelp(server, player, foe, id, pos, dist, reach, now, recoveryWait, out eval);
        return ApplyGuardRetreatPolicy(server, player, foe, id, pos, dist, reach, now, recoveryWait, st, ok, ref eval);
    }

    // Applies the agent's active retreat policy on top of base EvaluateGuardHelp results.
    internal static bool ApplyGuardRetreatPolicy(World server, Entity player, Entity foe, ObjectID id, float3 pos, float dist, EnemyReach reach, float now, bool recoveryWait, CombatScriptState st, bool baseOk, ref CombatGuardEval eval)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        var activeSt = st ?? AIBrain.CombatScriptActiveState;
        if (activeSt != null) activeSt.ActiveParams = P;
        if (P.Retreat.IsEffectivelyDefault) return baseOk;
        try
        {
            var em = server.EntityManager;
            bool boss = AICombatSense.IsBossEntity(em, foe, id);
            bool inBase = !boss && (AIWayLayer.Memory.InBase(pos.x, pos.z) || AIBrain.CombatScriptIsBaseFoe(foe));
            if (inBase) return baseOk;
            if (!baseOk)
            {
                if (boss || !P.Retreat.HitsFleeOff) return false;
                var foeKey = AIBrain.EntityKey(foe);
                if (AIBrain.CombatScriptGuardBreachCooldowns.IsFoeBlocked(foeKey, now) || AIBrain.CombatScriptGuardBreachCooldowns.IsApproachHeld(foeKey, now))
                    return false;
                bool reOk = EvaluateGuardHelp(server, player, foe, id, pos, dist, reach, now, recoveryWait, out var reEval, recheckWhileGuarding: true);
                if (!reOk || reEval.ArmSlot < 0 || reEval.PerSwing <= 0) return false;
                eval = reEval;
            }
            int myHp = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 0;
            int myMaxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
            float hpFrac = myMaxHp > 0 && myHp > 0 ? myHp / (float)myMaxHp : 0f;
            float3 mePos = AIBody.Pos(server, player);
            SampleRetreatFightFacts(server, player, mePos, myHp, myMaxHp, activeSt, P, now, 24f, out bool hasPotCount, out int potLeft, out bool hasReadyPot, out int downedAllies);
            var ef = new CombatEngageFacts
            {
                HasWeapon = eval.ArmSlot >= 0,
                Boss = boss,
                NoDamage = eval.ArmSlot < 0 || eval.PerSwing <= 0,
                HitsICanTake = eval.HitsICanTake,
                MaxHpHitsICanTake = eval.MaxHpHitsICanTake,
                HpRatio = hpFrac,
                OnlyOthers = true,
                RecoveryWait = recoveryWait,
                RangedKiteOk = eval.RangedKiteOnly,
                BaseFight = false,
                BossRetreatDisengage = !boss && !inBase && AIBrain.CombatScriptInBossRetreatDisengage(mePos.x, mePos.z, now),
                HasHpFrac = myMaxHp > 0,
                HpFrac = hpFrac,
                HasPotionCount = hasPotCount,
                InstantPotionsLeft = potLeft,
                HasReadyInstantPotion = hasReadyPot,
                InPotionSettle = activeSt != null && activeSt.IsInPotionSettle(now),
                DownedAllies = downedAllies,
            };
            var call = AICombatDecide.GuardRule(ef, P);
            if (!call.Decided || !call.Fight)
            {
                eval.Allow = false;
                eval.RangedKiteOnly = false;
                eval.Rule = call.Rule ?? "";
                eval.Why = call.Why ?? "";
                return false;
            }
            eval.Allow = true;
            eval.RangedKiteOnly = eval.UseRanged && call.Rule == "guard-help-ranged";
            eval.Rule = call.Rule ?? "";
            eval.Why = call.Why ?? "";
            return true;
        }
        catch
        {
            return baseOk;
        }
    }

    // Builds the 25x25 breach snapshot and runs Core/AIGuardBreach 3-pass planning.
    private static GuardBreachPlan PlanGuardBreach(
        World server, Entity player, float3 mePos, int2 meTile, int2 foeTile, EnemyReach reach,
        int keepMeleeSlot, int keepRangedSlot, float now, bool bypassCache)
    {
        var GP = GuardBreachParams.Default;
        int frame = Time.frameCount;
        string agentId = AIAgent.Cur?.Id ?? "";
        if (!bypassCache && frame == _breachCacheFrame && _breachCacheAgent == agentId
            && math.all(_breachCacheMe == meTile) && math.all(_breachCacheFoe == foeTile))
            return _breachCachePlan;

        using (AIFrameProf.S("guard.breach.plan"))
        {
        AIBrain.HostDoorLookNow(server, player);
        var tr = new AITileReader(server);
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var doors = AIDoorFacts.InWindowFactsLastByTile(server, meTile, GP.Radius + 1);
        var liveDoorSides = new HashSet<int2>();
        foreach (var kv in doors)
        {
            bool ew = !AIDoorPass.PassageEastWest(kv.Value.Kind, kv.Value.Variation);
            if (ew)
            {
                liveDoorSides.Add(kv.Key + new int2(1, 0));
                liveDoorSides.Add(kv.Key + new int2(-1, 0));
            }
            else
            {
                liveDoorSides.Add(kv.Key + new int2(0, 1));
                liveDoorSides.Add(kv.Key + new int2(0, -1));
            }
        }

        var cooldowns = AIBrain.CombatScriptGuardBreachCooldowns;
        bool canDig = AICombatArms.PeekPick(server, player, keepMeleeSlot, keepRangedSlot, out _, out int estMiningDmg);
        var classify = canDig ? AIWayLayer.ClassifyWall(server, player) : null;
        var wallHps = canDig ? AIWallData.WallEntityHealthsInWindow(server, meTile, GP.Radius) : null;
        var wallCache = new Dictionary<int, (bool ok, int maxHp, int red, ObjectID obj, bool explosive)>();
        var grid = new GuardBreachGrid(meTile.x, meTile.y, GP.Radius);

        int r = GP.Radius;
        for (int dx = -r; dx <= r; dx++)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                int2 t = new int2(meTile.x + dx, meTile.y + dy);
                bool inView = AIVision.CanSee(mePos, new float2(t.x, t.y));
                bool observed = inView || AITravel.Known(t);
                var inp = new BreachCellInput { Observed = observed };
                if (observed)
                {
                    if (doors.TryGetValue(t, out var dv))
                    {
                        inp.HasDoor = true;
                        inp.DoorOpen = dv.IsOpen;
                        inp.DoorOnCooldown = cooldowns.IsDoorBlocked((t.x, t.y), now);
                        inp.CanPassDoor = AIEdge.PassDoorTile(t);
                        inp.IsBaseDoor = AIEdge.IsBaseDoor(t);
                    }
                    else
                    {
                        tr.Read(t, out var cell);
                        if (cell.HasWall)
                        {
                            inp.HasWall = true;
                            inp.HasImmune = cell.HasImmune;
                            inp.CanDig = canDig;
                            inp.WallOnCooldown = cooldowns.IsWallBlocked((t.x, t.y), now);
                            var ef = AIEdge.WallFact(t);
                            inp.IsDoorSide = liveDoorSides.Contains(t) || ef.IsDoorSide;
                            if (canDig && !inp.IsDoorSide && !inp.WallOnCooldown && !inp.HasImmune)
                            {
                                int ts = cell.Wall.tileset;
                                if (!wallCache.TryGetValue(ts, out var wd))
                                {
                                    bool ok = AIWallData.TryGet(server, ts, out int maxHp, out int red, out ObjectID obj);
                                    bool exp = ok && obj != ObjectID.None && AIWallData.IsExplosive(server, obj);
                                    wd = (ok, maxHp, red, obj, exp);
                                    wallCache[ts] = wd;
                                }
                                inp.WallDataOk = wd.ok;
                                inp.PrefabMaxHp = wd.maxHp;
                                inp.WallReduction = wd.red;
                                inp.EstMiningDamage = estMiningDmg;
                                inp.IsExplosive = wd.explosive;
                                inp.WallObjId = (int)wd.obj;
                                inp.Tileset = ts;
                                if (wd.ok && estMiningDmg > wd.red && !wd.explosive)
                                {
                                    inp.CurrentTileHp = wallHps != null && wallHps.TryGetValue(t, out int liveHp) ? liveHp : -1;
                                    var pf = classify != null ? classify(t, wd.obj) : default;
                                    inp.IsProtectedBoundary = ef.Protected;
                                    inp.IsPlacedWall = pf.IsPlaced;
                                }
                            }
                        }
                        else
                        {
                            bool low = cell.HasFence || (cell.HasWater && !cell.HasBridge);
                            inp.Walkable = !low && cell.Walkable;
                            inp.BlockedByObject = blocked.Contains(t);
                        }
                    }
                }
                grid.AtRef(t.x, t.y) = AIGuardBreach.ClassifyBreachCell(in inp);
            }
        }

        var r49 = new GuardReach49Hint { Kind = reach.kind, Steps = reach.steps, Door = reach.door };
        if (AIEdge.ReachDoorAlt(server, player, foeTile, out int altSteps, out int2 altDoor))
        {
            r49.HasDoorAlt = true;
            r49.DoorAltSteps = altSteps;
            r49.DoorAltTile = (altDoor.x, altDoor.y);
        }
        int baseUsedOrReserved = AIBrain.CombatScriptGuardBaseWallsUsedOrReserved;
        bool debtWritable = AIDigFillDebtBook.CanWriteFor(AIPlayerSpikeMod.WorldIdNow);
        var plan = AIGuardBreach.Plan(
            grid,
            (meTile.x, meTile.y),
            (foeTile.x, foeTile.y),
            r49,
            canDig,
            baseUsedOrReserved,
            debtWritable,
            d => cooldowns.IsDoorBlocked(d, now),
            GP);

        if (!bypassCache)
        {
            _breachCacheFrame = frame;
            _breachCacheAgent = agentId;
            _breachCacheMe = meTile;
            _breachCacheFoe = foeTile;
            _breachCachePlan = plan;
        }
        return plan;
        }
    }

    // ---- the engage decision point, when the hook is about to take a fight (design 3.0 (나): the safety net's fight).
    // true: the decision leaves it (no melee weapon included). flee (2a-2): the hook takes it to run away (design 5.6) —
    // false with 'cannot flee', and the leave then lets the fight go as before. The measure mode does not ask (its programs
    // measure whatever passed the safety valve).
    public static bool Engage(World server, Entity player, float now, CombatScriptState st, Entity held, bool noMelee, out string why, out bool flee, out bool fleeHealth, out bool fleeUnwinnable, out string fleeFoeName, CombatEpisode ep = null)
    {
        why = ""; flee = false; fleeHealth = false; fleeUnwinnable = false; fleeFoeName = "";
        if (AICombatSwitch.Measure) return false;
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        st.ActiveParams = P;
        var sense = AICombatSense.Cur;
        sense.By.TryGetValue(held, out var foe);
        var f = Of(server, player, foe, sense, st, now);
        st.FoeAvoid = f.Ok ? f.Avoid : CombatAvoid.Unknown;   // review-2cp 상-2: the hook gives no hold body to an enemy that cannot be dodged
        if (f.Ok) st.HitsICanTakeNow = f.HitsICanTake;
        if (f.Ok && f.Taken.OneHit > 0) st.LastOneHit = f.Taken.OneHit;
        string arms = ""; bool otherArms = noMelee && AICombatArms.Ranged(server, player, out arms);
        bool rangedKiteOk = false;
        int rSlot = st.RangedSlot >= 0 ? st.RangedSlot : -1;
        if (rSlot < 0 && foe != null && f.Ok && !f.Boss)
        {
            try { rSlot = AICombatArms.PickRangedQuiet(server, player, -1); } catch { rSlot = -1; }
        }
        if (rSlot >= 0 && foe != null && f.Ok && !f.Boss)
        {
            bool rangedNoDmg = RangedSlotNoDamage(server, player, foe, st, rSlot, now);
            bool foeRanged = foe.Kind != null && foe.Kind.IsRanged;
            bool isCharger = CombatScriptSkill.CommitKind(foe);
            AICombatSense.Ground(server, player, sense, now);
            bool lineOpen = CombatScriptSkill.FireLineOf(server, player, sense, foe, st.Fire, now).Open;
            int threatsMe = 0;
            foreach (var sf in sense.Foes) if (sf.TargetsMe) threatsMe++;
            rangedKiteOk = AICombatDecide.RangedOneHitCanStart(
                true, rangedNoDmg, f.Boss, foeRanged, f.Avoid, lineOpen,
                foe.Dist, st.Fire.Max(P), foe.Zone, isCharger,
                Math.Max(st.Mine, threatsMe), AIBrain.CombatScriptRecoveryWait, P);
        }
        int threatsMeCount = 0;
        foreach (var sf in sense.Foes) if (sf.TargetsMe) threatsMeCount++;
        bool otherThreats = Math.Max(st.Mine, threatsMeCount) > 1;
        bool imminentHit = IsImminentHit(player, foe, sense, now, P);
        bool effNoMelee = noMelee && !rangedKiteOk;
        bool baseFight = st.BaseFight && !f.Boss;
        float hpFracNow = f.MyMaxHp > 0 && f.MyHp > 0 ? f.MyHp / (float)f.MyMaxHp : 0f;
        SampleRetreatFightFacts(server, player, sense.Me, f.MyHp, f.MyMaxHp, st, P, now, 24f, out bool hasPotCount, out int potLeft, out bool hasReadyPot, out int downedAllies);
        var ef = new CombatEngageFacts { HasWeapon = !effNoMelee, OtherArms = otherArms, Boss = f.Boss, BossAllowed = st.BossAllowed, NoDamage = rangedKiteOk ? false : f.Dealt.NoDamage, HitsToKill = f.HitsToKill, HitsICanTake = f.HitsICanTake, Avoid = f.Avoid, CannotFlee = CannotFleeNow(sense, st, now), Pursued = PursuedNow(server, player, sense, st, now), OnlyOthers = false /* the hook takes only a fight with an enemy that targets me (stage 5) */, HpRatio = hpFracNow, RecoveryWait = AIBrain.CombatScriptRecoveryWait, MaxHpHitsICanTake = f.MyMaxHp > 0 ? AICombatFacts.HitsICanTake(f.MyMaxHp, f.Taken.OneHit) : int.MaxValue, RangedKiteOk = rangedKiteOk, OtherThreats = otherThreats, ImminentHit = imminentHit, BaseFight = baseFight, BossRetreatDisengage = !f.Boss && !baseFight && AIBrain.CombatScriptInBossRetreatDisengage(sense.Me.x, sense.Me.z, now), HasHpFrac = f.MyMaxHp > 0, HpFrac = hpFracNow, HasPotionCount = hasPotCount, InstantPotionsLeft = potLeft, HasReadyInstantPotion = hasReadyPot, InPotionSettle = st.IsInPotionSettle(now), DownedAllies = downedAllies };
        var call = effNoMelee || f.Ok ? AICombatDecide.Engage(ef, P) : new CombatCall { Rule = "no-facts", Why = "" };
        bool acts = AICombatDecide.Acts(call, P);
        // 실기 뒤 고침 A: a leave that would run away plans the flight HERE with the body's own function (CombatScriptSkill.
        // FleeCanStart → PlanFlight; the plan is handed to the body). No place → 'cannot flee' ① now, and the rules decide again
        // with it (the line says cannotFlee=1) — never a take followed by a same-frame ① drop.
        st.FleeByBossDisengage = call.Decided && !call.Fight && acts && call.Rule == "boss-retreat-disengage";
        if (AICombatFlee.WouldFlee(call, acts, ef.CannotFlee) && !CombatScriptSkill.FleeCanStart(server, player, sense, foe, st, now))
        {
            if (call.Rule != "boss-retreat-disengage" || !st.FleePending(now))
            {
                ef.CannotFlee = true;
                call = effNoMelee || f.Ok ? AICombatDecide.Engage(ef, P) : call;
                acts = AICombatDecide.Acts(call, P);
            }
        }
        st.FleeByBossDisengage = call.Decided && !call.Fight && acts && !ef.CannotFlee && !call.NoFlee && call.Rule == "boss-retreat-disengage";
        st.RangedKiteOnly = call.Decided && call.Fight && call.Rule == "ranged-one-hit-kite";
        bool baseRangedStart = baseFight && call.Decided && call.Fight && rangedKiteOk && !st.Ranged;
        if (st.RangedKiteOnly || baseRangedStart)
        {
            string rwhy = st.RangedKiteOnly ? "ranged-one-hit-kite" : "base-ranged-kite";
            if (st.RangedSlot < 0)
            {
                st.RangedSlot = AICombatArms.PickRanged(server, player, st, rwhy, out var rarm);
                if (st.RangedSlot >= 0) st.RangedRecoil = rarm.Recoil;
            }
            if (st.RangedSlot >= 0)
            {
                st.Ranged = true;
                st.RangedWhy = rwhy;
                var rf = Of(server, player, foe, sense, st, now);
                if (rf.Ok) f = rf;
            }
            else st.RangedKiteOnly = false;
        }
        CloseOpenEngage(st, sense, ep);
        string engageLeave = AICombatDecide.LeaveRuleAfter("", call, acts);
        AICombatDecide.BeginEngageStretch(st, now, sense.Hp, sense.Measure.HitsCounted, Word(call, acts), engageLeave);
        st.LeaveRule = AICombatDecide.LeaveRuleAfter(st.LeaveRule, call, acts);
        AIYesNo.NoteCode(AIAgent.Cur, st.EngageNoteKey, "combat.engage", AICombatFacts.FactsJson(f, call, acts, st.FightN), AICombatDecide.EngageAnswer(acts, effNoMelee));
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT engage fight=#{st.FightN} e={st.HeldId} {f.Foe} rule={(call.Rule == "" ? "-" : call.Rule)} call={(call.Decided ? (call.Fight ? "fight" : "leave") : "none")}{(call.Decided && !call.Fight ? $" acted={(acts ? 1 : 0)}{(acts ? (call.NoFlee ? " (ranged option: " + arms + ")" : ef.CannotFlee ? " (cannot flee: " + st.CannotFleeWhy + " — let go)" : " (taken to run away)") : " (a leave for a health reason waits for InterimReleaseOn: taken)")}" : "")} cannotFlee={(ef.CannotFlee ? 1 : 0)}{(ef.Pursued ? " pursued=1" : "")}{(AICombatFlee.UsePlanned(st.FleePlanned, st.FightN, now) ? $" flight={st.FleePlanned.Kind}:'{st.FleePlanned.Label}' ({st.FleePlanned.Dest.x},{st.FleePlanned.Dest.y}) contact={(st.FleePlanned.Contact ? 1 : 0)}" : "")} why='{call.Why}' {(f.Ok ? AICombatFacts.Text(f) : "facts: not read")} avoidWhy='{f.AvoidWhy}'");
        if (call.Decided && !call.Fight && !acts) st.HeldBackSaid = true;
        why = $"{call.Why} (규칙 {call.Rule})";
        flee = acts && !ef.CannotFlee && !call.NoFlee; fleeHealth = call.Health;
        bool noDmgLeave = call.Decided && !call.Fight && call.Rule == "no-damage";
        if (noDmgLeave)
        {
            st.FleeByNoDamage = true;
            if (baseFight && held != Entity.Null) AIApproachRules.MarkStuckPass(held, now, P.StuckPassSeconds);
        }
        bool unw = !f.Boss && (noDmgLeave || AICombatDecide.IsUnwinnableFlee(ef.MaxHpHitsICanTake, !noMelee && f.Dealt.NoDamage, P));
        fleeUnwinnable = (flee || noMelee || noDmgLeave) && unw;
        fleeFoeName = fleeUnwinnable ? (f.Foe ?? "") : "";
        if (flee && call.Rule == "recovery-wait-flee") AIBrain.CombatScriptNoteRecoveryFlee(server, player, held, f.Foe, f.MyHp, f.MyMaxHp, f.HitsICanTake, now);
        return acts;   // with no way to run and no melee weapon the hook's own release says so
    }

    static bool RangedSlotNoDamage(World server, Entity player, AICombatSense.Foe foe, CombatScriptState st, int rSlot, float now)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return true;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            if (rSlot < 0 || rSlot >= buf.Length) return true;
            var item = buf[rSlot];
            if (item.objectID == ObjectID.None || PlayerController.ItemIsBroken(item.objectData)) return true;
            var me = MyEffects(server, player, now);
            var di = new CombatDealtIn { Me = me, CapWindow = AICombatCommit.HasCapWindow(foe.Id.ToString()) };
            di.HasStats = AIVitals.HitStats(AIVitals.HitKey(item.objectID, false), out di.StatsPerHit, out _);
            if (AIVitals.WeaponData(server, item.objectID, out int wd, out _, item.variation)) di.WeaponBase = wd;
            if (em.Exists(foe.E) && em.HasComponent<DamageReductionCD>(foe.E))
            {
                var dr = em.GetComponentData<DamageReductionCD>(foe.E);
                di.HasReduction = true; di.Reduction = dr.reduction; di.MaxPerHit = dr.maxDamagePerHit; di.MinPerHit = dr.minDamagePerHit;
            }
            var dealt = AICombatFacts.PerSwing(di);
            return dealt.NoDamage || dealt.PerSwingLow <= 0;
        }
        catch { return true; }
    }

    // ---- the escape decision point, every RuleSeconds of the fighting body (design 3.1 이탈; stage 5: Q2). When
    // AICombatDecide.Acts says so the caller runs away (2a-2: CombatScriptSkill.Leave), or lets the fight go when it cannot flee.
    // ⑥r (여러 마리 원거리 design 3.1판 3.10; B2 · 재검수 R1): others = the threats that target me beside the target (only the many body gives
    // them) — the worst one hit of all, the swings left summed (AICombatDecide.ManyEscape); null / empty: as before (1:1 unchanged)
    // 검수 1 차단 1: seenOf — each enemy's own largest hit seen (run.SeenBy; 0 none: the reckoned one), for the target and the others alike
    public static CombatCall Escape(World server, Entity player, AICombatSense.Foe target, AICombatSense.Reads sense, CombatScriptState st, float now, IList<AICombatSense.Foe> others = null, Func<int, int> seenOf = null, bool overlapFatal = false, string overlapWhy = null, bool exitClosing = false, string exitClosingWhy = null, bool imminentHit = false)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        st.ActiveParams = P;
        bool many = seenOf != null;   // 재검수 2 차단 1: in ⑥r the target too reads its own record always (others or not)
        var f = Of(server, player, target, sense, st, now, many ? seenOf(target.E.Index) : -1);
        if (!f.Ok) return CombatCall.None;
        st.HitsICanTakeNow = f.HitsICanTake;
        bool hasClock = st.EngageStartedAt >= 0f;
        float elapsed = hasClock ? Math.Max(0f, now - st.EngageStartedAt) : 0f;
        bool imm = imminentHit || IsImminentHit(player, target, sense, now, P);
        var xf = new CombatEscapeFacts { Threats = st.Threats, TargetHitsToKill = f.HitsToKill, WorstHitsICanTake = f.HitsICanTake, SumHitsToKill = f.HitsToKill, WeaponBroken = f.WeaponBroken, OtherWeapon = f.OtherWeapon, HasEngageClock = hasClock, EngageElapsed = elapsed, NewFoeOneHitDown = st.NewFoeOneHitDown, ImminentHit = imm, OverlapFatal = overlapFatal, OverlapWhy = overlapWhy, ExitClosing = exitClosing, ExitClosingWhy = exitClosingWhy };
        string worst = ""; bool targetDone = false;
        int worstOneHit = f.Taken.OneHit;
        st.LastOneHit = worstOneHit;
        int worstMaxHict = f.MyMaxHp > 0 && worstOneHit > 0 ? AICombatFacts.HitsICanTake(f.MyMaxHp, worstOneHit) : int.MaxValue;
        string worstName = f.Foe ?? (target != null ? target.Name : "");
        bool worstBoss = f.Boss;
        if (others != null && others.Count > 0)
        {
            int ow = int.MaxValue; int owOneHit = 0; int owMaxHict = int.MaxValue; bool owBoss = false; long os = 0; int n = 0;
            foreach (var o in others)
            {
                if (o == null) continue;
                var fo = o.Kind != null ? Of(server, player, o, sense, st, now, seenOf != null ? seenOf(o.E.Index) : 0) : default;
                int canTake, toKill, oOneHit; bool oBoss;
                if (fo.Ok) { canTake = fo.HitsICanTake; toKill = fo.HitsToKill; oOneHit = fo.Taken.OneHit; oBoss = fo.Boss; }
                else
                {
                    int seen = seenOf != null ? seenOf(o.E.Index) : 0;
                    var ti = new CombatTakenIn { Level = o.Level, NearData = AICombatSense.NearData(now, P), MyGearLevel = AICombatArms.GearLevel(server, player, st.MeleeSlot), MyMaxHp = sense.Hp, SeenMax = seen };
                    oOneHit = AICombatFacts.Taken(ti, P).OneHit;
                    canTake = AICombatFacts.HitsICanTake(sense.Hp, oOneHit);
                    toKill = Math.Max(1, f.HitsToKill == int.MaxValue ? 1 : f.HitsToKill);
                    oBoss = o.Kind != null && o.Kind.Boss;
                }
                int oMaxHict = f.MyMaxHp > 0 && oOneHit > 0 ? AICombatFacts.HitsICanTake(f.MyMaxHp, oOneHit) : int.MaxValue;
                n++;
                if (canTake < ow || (canTake == ow && oOneHit > owOneHit)) { ow = canTake; owOneHit = oOneHit; owMaxHict = oMaxHict; owBoss = oBoss; worst = o.Name; }
                os += toKill;
            }
            if (n > 0)
            {
                bool gone = !sense.By.ContainsKey(target.E);
                targetDone = AICombatDecide.TargetDone(f.HitsToKill, gone);
                if (!targetDone && (ow > f.HitsICanTake || (ow == f.HitsICanTake && owOneHit <= worstOneHit))) worst = target.Name;
                else { worstOneHit = owOneHit; worstMaxHict = owMaxHict; worstName = worst ?? ""; worstBoss = owBoss; }
                xf = AICombatDecide.ManyEscape(xf, ow, os >= int.MaxValue ? int.MaxValue : (int)os, n, gone); st.HitsICanTakeNow = xf.WorstHitsICanTake;
                st.LastOneHit = worstOneHit;
            }
        }
        xf.BaseFight = st.BaseFight && !worstBoss;
        xf.NoDamage = f.Dealt.NoDamage;
        float escHpFrac = f.MyMaxHp > 0 && f.MyHp > 0 ? f.MyHp / (float)f.MyMaxHp : 0f;
        SampleRetreatFightFacts(server, player, sense.Me, f.MyHp, f.MyMaxHp, st, P, now, 24f, out bool escHasPot, out int escPotLeft, out bool escHasReadyPot, out int escDownedAllies);
        xf.HasHpFrac = f.MyMaxHp > 0;
        xf.HpFrac = escHpFrac;
        xf.HasPotionCount = escHasPot;
        xf.InstantPotionsLeft = escPotLeft;
        xf.HasReadyInstantPotion = escHasReadyPot;
        xf.InPotionSettle = st.IsInPotionSettle(now);
        xf.DownedAllies = escDownedAllies;
        bool dangerReopened = false;
        if (!st.FleeRetry) TryReopenCannotFlee(server, player, sense, st, target, now, xf.WorstHitsICanTake, out dangerReopened);
        xf.Pursued = PursuedNow(server, player, sense, st, now, seenOf);
        xf.CannotFlee = dangerReopened ? false : CannotFleeNow(sense, st, now);
        xf.DangerReopened = dangerReopened;
        if (st.RangedKiteOnly && st.RangedSlot >= 0 && target != null)
        {
            bool foeRanged = target.Kind != null && target.Kind.IsRanged;
            bool isCharger = CombatScriptSkill.CommitKind(target);
            bool chargeSafe = false;
            if (isCharger)
            {
                var cv = CombatScriptSkill.CommitView(target, player, out _);
                chargeSafe = cv != null && (cv.phase == ChargePhase.Charging || cv.phase == ChargePhase.Vulnerable || cv.phase == ChargePhase.Recover);
            }
            xf.RangedKiteSafe = AICombatDecide.RangedOneHitCanKeep(xf.Threats, foeRanged, isCharger, chargeSafe, target.Dist, target.Zone, st.LineShutFor, P);
        }
        var call = AICombatDecide.Escape(xf, P);
        bool acts = call.Decided && AICombatDecide.Acts(call, P);
        if (dangerReopened)
        {
            if (acts)
            {
                var rp = st.FleePlanned;
                st.ClearCannotFlee();
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee reopened fight=#{st.FightN} at=({sense.Me.x:F1},{sense.Me.z:F1}) via={(rp != null ? rp.Kind + ":'" + rp.Label + "'" : "-")} requireExit=1");
            }
            else
            {
                st.FleePlanned = null;
            }
        }
        if (!call.Decided)
        {
            if (xf.HasEngageClock && xf.EngageElapsed < P.MinEngageSeconds && xf.WorstHitsICanTake != int.MaxValue && xf.WorstHitsICanTake <= P.EscapeMaxHitsToLeave && now - st.MinHoldLogAt >= 1f)
            {
                st.MinHoldLogAt = now;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT min-hold fight=#{st.FightN} e={st.HeldId} elapsed={AIFmt.F(xf.EngageElapsed, 1)}s/{AIFmt.F(P.MinEngageSeconds, 0)}s worstHitsICanTake={xf.WorstHitsICanTake}");
            }
            return call;
        }
        bool noDmgLeave = !call.Fight && call.Rule == "no-damage";
        if (noDmgLeave) st.FleeByNoDamage = true;
        call.Unwinnable = !call.Fight && !worstBoss && (noDmgLeave || AICombatDecide.IsUnwinnableFlee(worstMaxHict, false, P));
        call.UnwinnableFoe = call.Unwinnable ? (noDmgLeave ? (f.Foe ?? worstName ?? "") : (worstName ?? "")) : "";
        st.LeaveRule = AICombatDecide.LeaveRuleAfter(st.LeaveRule, call, acts);   // 2b 실기 낮-2: a leave that acts is kept for the round line (a later stay does not clear it)
        st.EngageLeaveRule = AICombatDecide.LeaveRuleAfter(st.EngageLeaveRule, call, acts);
        if (AICombatDecide.RetreatRecord(ref st.RetreatSaid, st.RetreatRule, call, acts, out bool answer))
        {
            st.RetreatRule = Word(call, acts);
            st.EngageRetreatRule = st.RetreatRule;
            AIYesNo.NoteCode(AIAgent.Cur, Key("retreat", st), "combat.retreat", AICombatFacts.FactsJson(f, call, acts, st.FightN), answer);   // the rule's answer (검수 S1)
            bool held = !call.Fight && !acts;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT retreat fight=#{st.FightN} e={st.HeldId} rule={call.Rule} call={(call.Fight ? "stay" : "leave")}{(call.Fight ? "" : $" acted={(acts ? 1 : 0)}{(acts ? "" : " (a leave for a health reason waits for InterimReleaseOn: fought on)")}")} why='{call.Why}' {AICombatFacts.Text(f)}{(worst != "" ? $" worst={worst} threats={xf.Threats} sumHitsToKill={xf.SumHitsToKill}{(targetDone ? " targetDone=1 (one swing left or dead: left out)" : "")}" : "")}");
            if (held) st.HeldBackSaid = true;
        }
        return call;
    }

    // Records the fight's final engage stretch outcome on its engage key.
    public static void NoteOutcome(CombatScriptState st, bool taken, float fightKilledAt, float fightAt, int hpEnd, int hits, bool downed, bool fled, bool escaped, bool released, string releaseWhy)
    {
        if (!AICombatDecide.CloseEngageStretch(st, closingPrior: false, taken, fightKilledAt, fightAt, hpEnd, hits, downed, fled, escaped, released, releaseWhy, out string key, out string outcomeJson)) return;
        try { AIYesNo.Note(AIAgent.Cur, key, outcomeJson); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the outcome note failed", e); }
    }

    // True when the foe has an imminent melee wind-up/strike within dodge reach, an airborne jump, or an active charge.
    internal static bool IsImminentHit(Entity player, AICombatSense.Foe f, AICombatSense.Reads sense, float now, CombatScriptParams P)
    {
        if (f == null || sense == null) return false;
        var tth = AICombatScript.TimeToHit(AICombatSense.ReadOf(f, sense, now), P);
        if ((tth.Case == CombatHitCase.Tell || tth.Case == CombatHitCase.Striking) && f.Dist <= f.Zone + P.DodgeReachPad)
            return true;
        if (f.JumpPhase == CombatJumpPhase.Air)
            return true;
        return CombatScriptSkill.ChargeOn(f, player);
    }

    static string Word(in CombatCall c, bool acts) => c.Rule == "" ? "" : c.Rule + (c.Decided ? (c.Fight ? ":fight" : acts ? ":leave" : ":leave-held") : "");
}
