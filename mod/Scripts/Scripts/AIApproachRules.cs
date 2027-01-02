// AIApproachRules — the approach rules' one place. Called every brain frame from AIBrain.CombatScriptStep right after the
// sense frame (also while a request upward is on its way).
//   (가) every frame, also in the combat mode: every enemy with a state (walked past, pre-strike) is judged for its end
//        (Core/AIApproachEnd.cs); the walked-past memory of the fight record and the let-go memory are kept tidy.
//   (나) only with the combat mode off, each enemy at most every JudgeSeconds, of the sense's foes that target me within the
//        combat range, are within PreStrikeTiles while the gather rules are in charge, or any while I was hit this frame:
//        1. walk past it (Core/AIPassBy.cs) — no threat; 2. pre-strike it (Core/AIPreStrike.cs) — the mode starts with it;
//        3. else the usual threat reading (AIEdge.ObserveThreat) — a threat starts the mode at once.
// The states are changed only here. The threat reading (AIEdge.AssessThreatWithinRange) reads IsPassing / IsPreStrike, which
// count a state only while it was updated within FreshSeconds.
// The retreat loop (Core/AIRetreatLoop.cs): the step facts carry the character's count (FillStepEnemies); a fight
// the step rules' R1 asked for after RetreatLoop.LoopMax retreats is judged here (JudgeLoop) and started as a pre-strike entry.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIApproachRules
{
    sealed class Run
    {
        public string World;                                                                  // the world it belongs to (another world starts over)
        public readonly Dictionary<Entity, ApproachEntry> Pass = new Dictionary<Entity, ApproachEntry>();
        public readonly Dictionary<Entity, ApproachEntry> Pre = new Dictionary<Entity, ApproachEntry>();
        public readonly Dictionary<Entity, float> Passed = new Dictionary<Entity, float>();   // when its pass ended (the fight record leaves it out a while)
        public readonly AIApproachBans<Entity> Bans = new AIApproachBans<Entity>();            // let go because the script did not take it
        public readonly Dictionary<Entity, (float markedAt, float until)> StuckPass = new Dictionary<Entity, (float, float)>(); // per-foe 15s stuck-pass expiry table
        public readonly Dictionary<Entity, AICombatScript.RangedQuietState> RangedQuiet = new Dictionary<Entity, AICombatScript.RangedQuietState>(); // per-foe repeated zero-contact sense-ranged suppression table
        public readonly Dictionary<Entity, float> SkipUntil = new Dictionary<Entity, float>(); // a pre-strike refused after the dear reads: not read again until
        public readonly Dictionary<Entity, float> JudgedAt = new Dictionary<Entity, float>();
        public readonly HashSet<Entity> FightSaid = new HashSet<Entity>(), SkipSaid = new HashSet<Entity>();
        public readonly List<(float t, float remain)> Samples = new List<(float, float)>();
        public int WalkFrame = -1; public bool Walking; public float Remain = -1f;
        public List<(int x, int y)> Path; public object PathOf; public int Extra; public bool Straight; public float2 To;
        public readonly RetreatLoop Loop = new RetreatLoop();                                   // the low-health retreats because of one enemy (the step rules' R1)
    }
    static readonly Dictionary<string, Run> _runs = new Dictionary<string, Run>(StringComparer.Ordinal);
    static Run Cur
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            string world = AIPlayerSpikeMod.WorldId ?? "";
            if (!_runs.TryGetValue(id, out var r) || r.World != world) _runs[id] = r = new Run { World = world };
            return r;
        }
    }
    static float _errAt = -99f;
    static readonly List<Entity> _gone = new List<Entity>();
    static readonly HashSet<long> _seen = new HashSet<long>();
    static readonly StepScriptParams LoopP = new StepScriptParams();   // the step rules' health line (FleeHpEnd) for the frame's check
    const float SkipSeconds = 3f;

    static bool Mine(out Run r) => _runs.TryGetValue(AIAgent.Cur.Id ?? "", out r) && r.World == (AIPlayerSpikeMod.WorldId ?? "");
    public static bool IsPassing(Entity e) => Mine(out var r) && r.Pass.TryGetValue(e, out var x) && AIApproachEnd.Fresh(x, Time.realtimeSinceStartup, ApproachParams.Default);
    public static bool IsPreStrike(Entity e) => Mine(out var r) && r.Pre.TryGetValue(e, out var x) && AIApproachEnd.Fresh(x, Time.realtimeSinceStartup, ApproachParams.Default);
    public static bool IsLoopFight(Entity e) => Mine(out var r) && r.Pre.TryGetValue(e, out var x) && x.Loop;
    public static void MarkStuckPass(Entity foe, float now, float seconds = 15f)
    {
        if (foe == Entity.Null) return;
        var run = Cur;
        if (run.StuckPass.Count >= 64 && !run.StuckPass.ContainsKey(foe)) run.StuckPass.Clear();
        run.StuckPass[foe] = (now, now + seconds);
        AIPlayerSpikeMod.Log($"PASS stuck-pass mark e={foe.Index} for {AIFmt.F(seconds, 0)}s until={AIFmt.F(now + seconds, 1)}");
    }
    public static bool IsStuckPassed(Entity foe, float now)
        => foe != Entity.Null && Mine(out var r) && r.StuckPass.TryGetValue(foe, out var p) && AICombatScript.StuckPassActive(p.until, now);
    public static void CheckStuckPassHitRelease(Entity foe, float hitMeAt)
    {
        if (foe == Entity.Null || !Mine(out var r)) return;
        if (r.StuckPass.TryGetValue(foe, out var p) && AICombatScript.StuckPassHitReleases(p.markedAt, hitMeAt))
        {
            r.StuckPass.Remove(foe);
            AIPlayerSpikeMod.Log($"PASS stuck-pass release e={foe.Index} hitMeAt={AIFmt.F(hitMeAt, 2)} > markedAt={AIFmt.F(p.markedAt, 2)}");
        }
    }
    public static void ResetRangedQuiet()
    {
        if (Mine(out var r)) r.RangedQuiet.Clear();
    }
    public static void NoteRangedQuietEnd(Entity foe, float now, CombatScriptParams P)
    {
        if (foe == Entity.Null) return;
        var run = Cur;
        if (run.RangedQuiet.Count >= 64 && !run.RangedQuiet.ContainsKey(foe)) run.RangedQuiet.Clear();
        run.RangedQuiet.TryGetValue(foe, out var st);
        bool suppressed = AICombatScript.NoteRangedQuietEnd(ref st, now, P);
        run.RangedQuiet[foe] = st;
        if (suppressed)
            AIPlayerSpikeMod.Log($"COMBAT-ENTRY ranged-quiet-pass e={foe.Index} count={st.Count} suppress={AIFmt.F(P.RangedQuietPassSeconds, 0)}s");
    }
    public static void ClearRangedQuiet(Entity foe)
    {
        if (foe == Entity.Null || !Mine(out var r)) return;
        r.RangedQuiet.Remove(foe);
    }
    static bool ShouldReleaseRangedQuiet(Entity foe, in AICombatScript.RangedQuietState st, float hitMeAt, bool rangedAttackingMe, bool blocked)
    {
        if (!AICombatScript.RangedQuietShouldRelease(st, hitMeAt, rangedAttackingMe, blocked)) return false;
        AIPlayerSpikeMod.Log($"COMBAT-ENTRY ranged-quiet-release e={foe.Index} hit={(hitMeAt > st.PassSetAt ? 1 : 0)} attacking={(rangedAttackingMe && !blocked ? 1 : 0)}");
        return true;
    }
    public static bool IsRangedQuietPassed(Entity foe, float now, float hitMeAt, bool rangedAttackingMe, bool blocked)
    {
        if (foe == Entity.Null || !Mine(out var r)) return false;
        if (!r.RangedQuiet.TryGetValue(foe, out var st) || !AICombatScript.RangedQuietActive(st, now)) return false;
        if (ShouldReleaseRangedQuiet(foe, st, hitMeAt, rangedAttackingMe, blocked))
        {
            r.RangedQuiet.Remove(foe);
            return false;
        }
        return true;
    }
    // the fight record (AIExperience) opens no fight for an enemy being walked past or one whose pass ended within PassedKeepSeconds
    public static bool ExcludeFromFight(Entity e)
    {
        if (!Mine(out var r)) return false;
        float now = Time.realtimeSinceStartup;
        return r.Pass.TryGetValue(e, out var x) && AIApproachEnd.Fresh(x, now, ApproachParams.Default)
            || r.Passed.TryGetValue(e, out float at) && now - at <= ApproachParams.Default.PassedKeepSeconds;
    }

    public static void Frame(World server, Entity player, AICombatSense.Reads sense, float now, float range, Func<string, bool> enter)
    {
        using var prof = AIFrameProf.S("approach");
        var A = ApproachParams.Default;
        var run = Cur;
        bool modeOn = AIBrain.CombatModeOn;
        bool gathering = AIBrain.GatherScriptInCharge;
        try { Tidy(server, player, sense, now, modeOn, gathering, run, A); }
        catch (Exception e) { Err("the state tidy failed (the states are dropped)", e, now); run.Pass.Clear(); run.Pre.Clear(); }
        // the retreat loop's health line on every frame: a recovery between step builds clears it too (this frame's sense reads)
        if (sense != null && run.Loop.Any && sense.Hp >= 0 && sense.PrevMax > 0 && sense.Hp >= LoopP.FleeHpEnd * sense.PrevMax) run.Loop.Recovered();
        if (modeOn || sense == null) return;
        if (AIPrecisionTacticRuntime.SuppressThreat) return;
        run.Loop.DropStale(now);
        if (run.Loop.FightAsk >= 0 && JudgeLoop(server, player, sense, now, range, run))
        {
            enter("loopfight");
            return;
        }
        bool hurt = sense.HurtNow;
        int targeting = 0;
        foreach (var f in sense.Foes) if (f.TargetsMe) targeting++;
        if (run.JudgedAt.Count > 64) run.JudgedAt.Clear();
        foreach (var f in sense.Foes)
        {
            if (IsStuckPassed(f.E, now)) continue;
            if (f.Kind != null && f.Kind.Boss && AICombatBoss.IsSupported((int)f.Id)
                && AICombatBossRead.IsBossAllowed(server, f.E, f.Id, f.Pos))
            {
                float bDist = AICombatBossRead.EffectiveBossDist(server.EntityManager, f.E, f.Id, sense.Me, f.Pos, f.Dist);
                if (!AICombatBossRead.CanEnterBossProactive(server, player, f.E, f.Id, f.Pos, bDist, f.DirectTargetsMe, AICombatBossRead.BossHitMeRecently(f.E, now)))
                    continue;
            }
            bool rangedOpen = AIBrain.CombatScriptRangedOpenFoe(f, now);
            bool inSet = f.TargetsMe && f.Dist <= range || gathering && f.Dist <= A.PreStrikeTiles || hurt || rangedOpen;
            if (!inSet) continue;
            if (!hurt && !rangedOpen && run.JudgedAt.TryGetValue(f.E, out float t0) && now - t0 < A.JudgeSeconds) continue;
            run.JudgedAt[f.E] = now;
            if (f.TargetsMe && JudgePass(server, player, sense, f, targeting, now, run, A)) continue;
            if (!f.TargetsMe && !rangedOpen && gathering && JudgePre(server, player, sense, f, now, run, A))
            {
                ClearRangedQuiet(f.E);
                AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range);   // the entry words (threatWhy) and the history
                enter("prestrike");
                return;
            }
            if (rangedOpen)
            {
                AIEdge.RecordRangedOpenThreat(f.E, f.Id, f.Dist);
                AIPlayerSpikeMod.Log($"COMBAT-ENTRY sense-ranged e={f.E.Index} {f.Id} {f.Dist:F1}칸: 원거리 사선 개방으로 바로 진입");
                enter("sense-ranged");
                AIBrain.NoteCombatEntryRanged(f.E);
                return;
            }
            if (!f.TargetsMe && !hurt) continue;
            if (f.Dist <= range && AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range))
            {
                ClearRangedQuiet(f.E);
                AIPlayerSpikeMod.Log($"COMBAT-ENTRY sense e={f.E.Index} {f.Id} {f.Dist:F1}칸: {(f.TargetsMe ? "노림 8칸 안" : "맞음")}으로 바로 진입");
                enter("sense");
                return;
            }
        }
    }

    // ---- (가) the ends, every frame
    static void Tidy(World server, Entity player, AICombatSense.Reads sense, float now, bool modeOn, bool gathering, Run run, ApproachParams A)
    {
        if (run.Pass.Count == 0 && run.Pre.Count == 0 && run.Passed.Count == 0 && run.Bans.Count == 0 && run.SkipUntil.Count == 0 && run.StuckPass.Count == 0 && run.RangedQuiet.Count == 0) return;
        bool moving = run.Pass.Count > 0 && DestWalk(server, player, now, run);
        _gone.Clear();
        foreach (var kv in run.Pass)
        {
            AICombatSense.Foe f = null; bool inSense = sense != null && sense.By.TryGetValue(kv.Key, out f);
            var i = new ApproachEndIn { Now = now, InSense = inSense, TargetsMe = inSense && f.TargetsMe, ModeOn = modeOn, Moving = moving, Dist = inSense ? f.Dist : 99f };
            var st = AIApproachEnd.Step(kv.Value, i, A);
            if (st == ApproachEndStep.Keep) continue;
            _gone.Add(kv.Key);
            if (st == ApproachEndStep.PassEndShaken || st == ApproachEndStep.PassEndArrived) { if (run.Passed.Count >= A.MemoryCap) run.Passed.Clear(); run.Passed[kv.Key] = now; }
            string give = "";
            if (inSense && f.Kind != null) try { if (AIGameFacts.Monster((int)f.Id, Variation(server, kv.Key), out var gm) == GameFactsHit.Found && gm.chaseGiveUpMinSec.HasValue) give = $" giveup={gm.chaseGiveUpMinSec:0.#}~{gm.chaseGiveUpMaxSec ?? gm.chaseGiveUpMinSec:0.#}s"; } catch { }
            AIPlayerSpikeMod.Log($"{AIApproachEnd.Word(st)} e={kv.Value.Id} {kv.Value.Name} d={(inSense ? f.Dist.ToString("F1") : "-")} t={now - kv.Value.StartAt:F1}s{give}");
        }
        foreach (var e in _gone) run.Pass.Remove(e);
        _gone.Clear();
        foreach (var kv in run.Pre)
        {
            AICombatSense.Foe f = null; bool inSense = sense != null && sense.By.TryGetValue(kv.Key, out f);
            var i = new ApproachEndIn { Now = now, InSense = inSense, TargetsMe = inSense && f.TargetsMe, ModeOn = modeOn, Dist = inSense ? f.Dist : 99f, Comes = !AIEdge.LastAssessedNoWay(kv.Key), ScriptHolds = AIBrain.CombatScriptInCharge, Gathering = gathering };
            var st = AIApproachEnd.Step(kv.Value, i, A);
            if (st == ApproachEndStep.Keep) continue;
            _gone.Add(kv.Key);
            bool ban = st == ApproachEndStep.PreDropNotHeld;
            if (ban) run.Bans.Ban(kv.Key, now, A.PreStrikeBanSeconds, A.MemoryCap);
            AIPlayerSpikeMod.Log($"{AIApproachEnd.Word(st)} e={kv.Value.Id} {kv.Value.Name} d={(inSense ? f.Dist.ToString("F1") : "-")} taken={(kv.Value.Taken ? 1 : 0)}{(kv.Value.Loop ? " kind=loop" : "")} t={now - kv.Value.StartAt:F1}s{(ban ? $" — not pre-struck again for {A.PreStrikeBanSeconds:F0}s or until out of sight" : "")}");
        }
        foreach (var e in _gone) run.Pre.Remove(e);
        _gone.Clear();
        foreach (var kv in run.Passed)
            if (now - kv.Value > A.PassedKeepSeconds || sense == null || !sense.By.TryGetValue(kv.Key, out var f) || modeOn && f.TargetsMe) _gone.Add(kv.Key);   // old, out of sight, or fought now
        foreach (var e in _gone) run.Passed.Remove(e);
        _gone.Clear();
        foreach (var k in run.Bans.Keys) if (!run.Bans.Banned(k, now) || sense == null || !sense.By.ContainsKey(k)) _gone.Add(k);
        foreach (var e in _gone) { run.Bans.Forget(e); run.SkipSaid.Remove(e); }
        _gone.Clear();
        foreach (var kv in run.SkipUntil) if (now >= kv.Value) _gone.Add(kv.Key);
        foreach (var e in _gone) run.SkipUntil.Remove(e);
        if (run.StuckPass.Count > 0)
        {
            _gone.Clear();
            foreach (var kv in run.StuckPass)
            {
                if (!AICombatScript.StuckPassActive(kv.Value.until, now)) { _gone.Add(kv.Key); continue; }
                if (sense != null && sense.By.TryGetValue(kv.Key, out var sf) && AICombatScript.StuckPassHitReleases(kv.Value.markedAt, sf.HitMeAt))
                {
                    _gone.Add(kv.Key);
                    AIPlayerSpikeMod.Log($"PASS stuck-pass release e={kv.Key.Index} hitMeAt={AIFmt.F(sf.HitMeAt, 2)} > markedAt={AIFmt.F(kv.Value.markedAt, 2)}");
                }
            }
            foreach (var e in _gone) run.StuckPass.Remove(e);
        }
        if (run.RangedQuiet.Count > 0)
        {
            var P = CombatScriptParams.Default;
            _gone.Clear();
            foreach (var kv in run.RangedQuiet)
            {
                bool active = AICombatScript.RangedQuietActive(kv.Value, now);
                if (!active && now - kv.Value.FirstAt > P.RangedQuietWindowSeconds) { _gone.Add(kv.Key); continue; }
                if (active && sense != null && sense.By.TryGetValue(kv.Key, out var sf)
                    && ShouldReleaseRangedQuiet(kv.Key, kv.Value, sf.HitMeAt, sf.RangedAttackingMe, sf.Blocked))
                    _gone.Add(kv.Key);
            }
            foreach (var e in _gone) run.RangedQuiet.Remove(e);
        }
        if (run.Pass.Count == 0) { run.FightSaid.Clear(); run.Samples.Clear(); }
    }

    // True when the enemy is a non-boss inside the main base (used to disable non-combat avoidance and pass-by).
    private static bool IsNonBossInBase(Entity e, ObjectID id, float3 pos)
    {
        var sense = AICombatSense.Cur;
        if (sense != null && sense.By.TryGetValue(e, out var sf) && sf.Kind != null && sf.Kind.Boss) return false;
        var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
        if (server != null && server.IsCreated)
        {
            try { return AICombatSense.IsNonBossInBase(server.EntityManager, e, id, pos); } catch { }
        }
        return AIWayLayer.Memory.InBase(pos.x, pos.z)
            && !AICombatBoss.IsSupported((int)id)
            && !(id != ObjectID.None && AICombatHandoff.IsBossName(id.ToString()));
    }

    // ---- (나) 1: walk past it
    static bool JudgePass(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe f, int targeting, float now, Run run, ApproachParams A)
    {
        if (IsNonBossInBase(f.E, f.Id, f.Pos) || AIBrain.CombatScriptIsBaseFoe(f.E))
        {
            run.Pass.Remove(f.E);
            return false;
        }
        var P = CombatScriptParams.Default;
        bool dest = DestWalk(server, player, now, run);
        var k = f.Kind;
        float myWalk = P.Walk * (sense.MySlow > 0f ? sense.MySlow : 1f);
        bool onWay = false;
        if (dest)
        {
            var me = sense.Me;
            if (run.Straight) onWay = AIPassBy.OnSegment(me.x, me.z, run.To.x, run.To.y, f.Pos.x, f.Pos.z, A.PassAheadTiles, A.PassAheadNear);
            else AIPassBy.Remain(run.Path, me.x, me.z, run.Extra, f.Pos.x, f.Pos.z, A.PassAheadTiles, A.PassAheadNear, out onWay);
        }
        var i = new PassByIn
        {
            HasDest = dest, TargetingMe = targeting,
            Ranged = k != null && k.IsRanged, Boss = k != null && k.Boss, Chase = k != null ? k.Chase : -1f,
            Charge = k != null && k.Charge, Jump = k != null && k.Jump, LungeMax = k != null ? k.LungeMax : 0f,
            MyWalk = myWalk, Gap = f.Dist, Reach = k != null && k.Reach > 0f ? k.Reach : P.FoeReachFallback,
            HurtRecent = AIVitals.HurtRecently(A.HurtSeconds, now) || now - f.HitMeAt <= A.HurtSeconds,
            OnWayAhead = onWay, Progress = dest ? Progress(run, now, A) : -1f, Remain = dest ? run.Remain : -1f, Passing = run.Pass.ContainsKey(f.E),
        };
        bool pass = AIPassBy.Decide(i, A, P, out string why);
        run.Pass.TryGetValue(f.E, out var e);
        if (pass)
        {
            if (e == null)
            {
                run.Pass[f.E] = e = new ApproachEntry { Kind = ApproachKind.Pass, Id = f.E.Index, Name = f.Id.ToString(), StartAt = now, LastTargetAt = now, StartGap = f.Dist };
                AIPlayerSpikeMod.Log($"PASS start e={f.E.Index} {f.Id} gap={f.Dist:F1} chase={i.Chase:F1} walk={myWalk:F1} remain={i.Remain:F0} arrive_gap={AIPassBy.ArriveGap(f.Dist, myWalk, i.Chase, i.Remain):F1} — {why}");
            }
            e.UpdatedAt = now;
            return true;
        }
        if (e != null) { run.Pass.Remove(f.E); AIPlayerSpikeMod.Log($"PASS break: {why} e={f.E.Index} {f.Id} d={f.Dist:F1} t={now - e.StartAt:F1}s"); }
        else if (dest && run.FightSaid.Add(f.E)) AIPlayerSpikeMod.Log($"PASS fight e={f.E.Index} {f.Id} d={f.Dist:F1} why={why}");
        return false;
    }

    // ---- (나) 2: pre-strike it
    static bool JudgePre(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe f, float now, Run run, ApproachParams A)
    {
        if (AIBrain.CombatScriptRecoveryWait) return false;
        if (AIWayLayer.Memory.InRespawnGrace(now)) return false;
        if (run.Pre.ContainsKey(f.E) || run.SkipUntil.ContainsKey(f.E)) return false;
        if (run.Bans.Banned(f.E, now)) { SaySkip(run, f, "방금 놓음(전투 스크립트가 맡지 않음)"); return false; }
        var em = server.EntityManager;
        bool guard = false;
        try { guard = AIEdge.TargetsMate(server, f.E, player) != MateTarget.None; } catch { }
        if (guard) { SaySkip(run, f, "동료를 노림 → 보호 규칙"); return false; }
        int others = 0;
        foreach (var o in sense.Foes) if (o.E != f.E && !AIEdge.LastAssessedNoWay(o.E)) others++;
        bool kindOk = false, chaseOff = false;
        try { kindOk = AICombatScript.KindOk(AICombatSense.ThreatOf(em, f.E, f.Id), out _, out _); } catch { }
        try { chaseOff = AIGameFacts.Monster((int)f.Id, Variation(server, f.E), out var gm) == GameFactsHit.Found && gm.chaseDisabled == true; } catch { }
        int max = 0;
        try { if (em.HasComponent<HealthCD>(player)) max = AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)); } catch { }
        var i = new PreStrikeIn
        {
            Gathering = true, Dist = f.Dist, Comes = !AIEdge.LastAssessedNoWay(f.E), TargetsMe = f.TargetsMe, OtherWayFoes = others, KindOk = kindOk,
            Boss = f.Kind != null && f.Kind.Boss, ChaseDisabled = chaseOff, HpFrac = max > 0 && sense.Hp >= 0 ? (float)sense.Hp / max : 1f,
        };
        bool take = AIPreStrike.Decide(i, A, out string why);
        if (take)
        {
            // the dear reads last: the way here, then one hit of it on me
            try { i.Comes = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, f.Pos), f.Id, f.E).comes; } catch { i.Comes = false; }
            try { i.OneHitDown = AICombatRules.LeaveCheck(server, player, sense, new List<AICombatSense.Foe> { f }, _ => 0, now).HitsICanTake <= CombatScriptParams.Default.OneHitDown; } catch { i.OneHitDown = true; }
            take = AIPreStrike.Decide(i, A, out why);
            if (!take) { if (run.SkipUntil.Count > A.MemoryCap) run.SkipUntil.Clear(); run.SkipUntil[f.E] = now + SkipSeconds; }   // the dear reads not again at once
        }
        if (!take) { SaySkip(run, f, why); return false; }
        run.Pre[f.E] = new ApproachEntry { Kind = ApproachKind.PreStrike, Id = f.E.Index, Name = f.Id.ToString(), StartAt = now, UpdatedAt = now };
        AIPlayerSpikeMod.Log($"PRESTRIKE take e={f.E.Index} {f.Id} {f.Dist:F1}칸 targetsMe=0 — {why}");
        return true;
    }

    // ---- the retreat loop's fight: the enemy the step rules' R1 asked to fight after RetreatLoop.LoopMax retreats. The
    // pre-strike's reads without its gathering, 4 tiles and health line: no other enemy with a way, not after a mate, a kind the
    // script takes, no boss, not just let go, a way here, not down in one hit of it (a kind that does not chase is fought too).
    // Refused (not asked again until the count goes): after a mate, a kind the script does not take, a boss. Not now (not asked
    // again before the next counted retreat): not in the sense, targeting me already (the usual entry has it), beyond the combat
    // range, another enemy with a way, just let go, no way here, down in one hit of it.
    static bool JudgeLoop(World server, Entity player, AICombatSense.Reads sense, float now, float range, Run run)
    {
        if (AIBrain.CombatScriptRecoveryWait) return false;
        if (AIWayLayer.Memory.InRespawnGrace(now)) return false;
        long id = run.Loop.FightAsk;
        AICombatSense.Foe f = null;
        foreach (var x in sense.Foes) if (RetreatLoop.Key(x.E.Index, x.E.Version) == id) { f = x; break; }
        string why = null; bool refuse = false;
        if (f == null) why = "감지 밖";
        else if (IsStuckPassed(f.E, now)) why = "정체 15초 지나치기 중";
        else if (f.TargetsMe) why = "이미 나를 노림";
        else if (f.Dist > range) why = $"싸움 거리 {AIFmt.F(range, 0)}칸 밖";
        else
        {
            var em = server.EntityManager;
            int others = 0;
            foreach (var o in sense.Foes) if (o.E != f.E && !AIEdge.LastAssessedNoWay(o.E)) others++;
            bool guard = false, kindOk = false, comes = false, oneHit = true;
            try { guard = AIEdge.TargetsMate(server, f.E, player) != MateTarget.None; } catch { }
            try { kindOk = AICombatScript.KindOk(AICombatSense.ThreatOf(em, f.E, f.Id), out _, out _); } catch { }
            if (guard) { why = "동료를 노림 → 보호 규칙"; refuse = true; }
            else if (!kindOk) { why = "스크립트가 맡지 않는 종"; refuse = true; }
            else if (f.Kind != null && f.Kind.Boss) { why = "보스"; refuse = true; }
            else if (others > 0) why = $"다른 적 {others}마리";
            else if (run.Bans.Banned(f.E, now)) why = "방금 놓음(전투 스크립트가 맡지 않음)";
            else
            {
                try { comes = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, f.Pos), f.Id, f.E).comes; } catch { comes = false; }
                try { oneHit = AICombatRules.LeaveCheck(server, player, sense, new List<AICombatSense.Foe> { f }, _ => 0, now).HitsICanTake <= CombatScriptParams.Default.OneHitDown; } catch { oneHit = true; }
                if (!comes) why = "올 길 없음";
                else if (oneHit) why = "한 대에 쓰러질 수 있음";
            }
        }
        if (why != null)
        {
            run.Loop.Answer(id, false, refuse);
            string at = f != null ? $"{f.Id} {AIFmt.F(f.Dist, 1)}칸" : "-";
            AIPlayerSpikeMod.Log($"LOOPFIGHT skip e={RetreatLoop.Idx(id)} {at} why={why}{(refuse ? " — retreats again, not asked again until the count goes" : " — retreats, asked again after the next counted retreat")}");
            return false;
        }
        run.Pre[f.E] = new ApproachEntry { Kind = ApproachKind.PreStrike, Loop = true, Id = f.E.Index, Name = f.Id.ToString(), StartAt = now, UpdatedAt = now };
        AIPlayerSpikeMod.Log($"LOOPFIGHT take e={f.E.Index} {f.Id} {AIFmt.F(f.Dist, 1)}칸 targetsMe=0 — 같은 적 때문에 물러나기 {RetreatLoop.LoopMax}번 뒤");
        run.Loop.Answer(id, true, false);
        AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range);   // the entry words (threatWhy) and the history
        return true;
    }

    static void SaySkip(Run run, AICombatSense.Foe f, string why)
    {
        if (run.SkipSaid.Count > 64) run.SkipSaid.Clear();
        if (run.SkipSaid.Add(f.E)) AIPlayerSpikeMod.Log($"PRESTRIKE skip e={f.E.Index} {f.Id} {f.Dist:F1}칸 why={why}");
    }

    // ---- the destination walk of the move rules: a goto / home / grave step whose walk runs (TunnelSkill: the plan's remaining
    // tiles; FastWalk: the straight distance). Read once a frame. The remaining tiles are sampled for the progress.
    static bool DestWalk(World server, Entity player, float now, Run run)
    {
        int frame = Time.frameCount;
        if (run.WalkFrame == frame) return run.Walking;
        run.WalkFrame = frame; run.Walking = false; run.Remain = -1f; run.Straight = false;
        try
        {
            if (!AIBrain.MoveScriptInCharge || !(MoveRunState.IsDest(AIBrain.Goal.kind) || AIBrain.DestApproachOn)) { run.Samples.Clear(); return false; }
            var cur = AIBody.Current;
            if (cur == null || cur.Status != SkillStatus.Running) { run.Samples.Clear(); return false; }
            var me = AIBody.Pos(server, player);
            if (cur is TunnelSkill ts)
            {
                if (!ts.IsFastWalk && ts.PlanNow != null && ts.PlanNow.path.Count > 0)
                {
                    var plan = ts.PlanNow;
                    if (!ReferenceEquals(run.PathOf, plan) || run.Path == null || run.Path.Count != plan.path.Count)   // copied once per plan
                    {
                        var l = new List<(int x, int y)>(plan.path.Count);
                        foreach (var p in plan.path) l.Add((p.x, p.y));
                        run.Path = l; run.PathOf = plan;
                    }
                    run.Extra = plan.partial ? plan.estRestTiles : 0;
                    run.Remain = AIPassBy.Remain(run.Path, me.x, me.z, run.Extra, 0f, 0f, 0, 0f, out _);
                }
                else if (ts.IsFastWalk)
                {
                    run.Straight = true; run.To = (float2)ts.Target;
                    run.Remain = math.distance(me.xz, run.To);
                }
                else { run.Samples.Clear(); return false; }
            }
            else { run.Samples.Clear(); return false; }
            run.Walking = run.Remain >= 0f;
            if (run.Walking)
            {
                run.Samples.Add((now, run.Remain));
                while (run.Samples.Count > 0 && now - run.Samples[0].t > 3f) run.Samples.RemoveAt(0);
            }
        }
        catch (Exception e) { Err("the walk read failed (no walk past)", e, now); run.Walking = false; }
        return run.Walking;
    }

    // the remaining tiles shrunk over the last window (-1: less than a window of samples)
    static float Progress(Run run, float now, ApproachParams A)
    {
        if (run.Samples.Count < 2) return -1f;
        var first = run.Samples[0];
        if (now - first.t < A.PassProgressWindow) return -1f;
        (float t, float remain) at = first;
        foreach (var s in run.Samples) { if (now - s.t >= A.PassProgressWindow) at = s; else break; }
        return (at.remain - run.Remain) * A.PassProgressWindow / Math.Max(1e-3f, now - at.t);
    }

    static int Variation(World server, Entity e)
    {
        var em = server.EntityManager;
        return em.Exists(e) && em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).variation : 0;
    }

    static void Err(string what, Exception e, float now)
    {
        if (now - _errAt < 30f) return;
        _errAt = now;
        AIPlayerSpikeMod.LogError($"approach rules: {what} (this line at most every 30 s)", e);
    }

    // ---- a step rules' row's enemy facts (gather, craft, move builds): from the row's place to the nearest enemy in view (enemies
    // assessed 'cannot come' left out; -1 none), and whether an enemy kind that took that much health in one hit is within dangerTiles
    // of it. A row with no place (hasTile false) has none: -1, false
    public static void RowEnemies(bool hasTile, int2 tile, AIObservation o, float dangerTiles, out float dist, out bool oneHit)
    {
        dist = -1f; oneHit = false;
        if (!hasTile) return;
        foreach (var e in o.enemies)
        {
            if (AIEdge.LastAssessedCannotCome(e.entity)) continue;
            if (IsNonBossInBase(e.entity, e.id, e.pos)) continue;
            float ed = math.distance(e.pos.xz, (float2)tile);
            if (dist < 0f || ed < dist) dist = ed;
            int lh = AIVitals.LethalHit(e.id);
            if (ed <= dangerTiles && lh > 0 && o.health <= lh) oneHit = true;
        }
    }

    // ---- the step rules' enemy facts (gather, craft, move builds): EnemyDist / OneHitNear as before (enemies assessed 'cannot
    // come' left out), EnemyDistWay (a way here, targeting me or not) and EnemyDistAware (a way here, targeting me or within
    // PreStrikeTiles). An enemy being walked past now (a fresh pass) is left out of all of them; a kind read with no attack at all (cattle, a
    // cocoon) is left out of the two new ones.
    public static void FillStepEnemies(AIObservation o, StepFacts f, StepScriptParams P)
    {
        var A = ApproachParams.Default;
        var sense = AICombatSense.Cur;
        float way = -1f, aware = -1f; bool unaware = false; long wayE = -1; string wayName = "";
        foreach (var e in o.enemies)
        {
            if (IsPassing(e.entity)) continue;   // being walked past now (a pass that ended counts again)
            if (IsNonBossInBase(e.entity, e.id, e.pos)) continue;
            if (!AIEdge.LastAssessedCannotCome(e.entity))
            {
                if (f.EnemyDist < 0f || e.dist < f.EnemyDist) f.EnemyDist = e.dist;
                int lethal = AIVitals.LethalHit(e.id);
                if (!P.HitsFleeOff && e.dist <= P.DangerTiles && lethal > 0 && o.health <= lethal) f.OneHitNear = true;   // this kind took that much health to 0 in one hit
            }
            if (AIEdge.LastAssessedNoWay(e.entity)) continue;
            AICombatSense.Foe sf = null;
            bool inSense = sense != null && sense.By.TryGetValue(e.entity, out sf);
            if (inSense && sf.Kind != null && sf.Kind.Known && !sf.Kind.Melee && !sf.Kind.Jump && !sf.Kind.Range && !sf.Kind.Charge && !sf.Kind.Touch) continue;
            bool tm = inSense && sf.TargetsMe;
            if (way < 0f || e.dist < way) { way = e.dist; unaware = !tm; wayE = RetreatLoop.Key(e.entity.Index, e.entity.Version); wayName = e.id.ToString(); }
            if ((tm || e.dist <= A.PreStrikeTiles) && (aware < 0f || e.dist < aware)) aware = e.dist;
        }
        f.EnemyDistWay = way; f.EnemyWayUnaware = unaware; f.EnemyDistAware = aware;
        f.EnemyWayE = way >= 0f ? wayE : -1; f.EnemyWayName = way >= 0f ? wayName : "";
        var loop = Cur.Loop;
        if (loop.Log == null) loop.Log = AIPlayerSpikeMod.Log;
        _seen.Clear();
        foreach (var e in o.enemies) { long k = RetreatLoop.Key(e.entity.Index, e.entity.Version); _seen.Add(k); if (loop.Count(k) > 0) loop.See(k, e.pos.x, e.pos.z); }
        var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
        loop.Tick(f.MaxHp > 0 && f.Hp >= P.FleeHpEnd * f.MaxHp, _seen, f.Now, o.pos.x, o.pos.z, o.half.x, o.half.y, key => Alive(server, key));
        f.Loop = loop;
    }

    // a counted enemy's life for the retreat loop: 1 alive, 0 dead (gone from the world or health 0), -1 cannot read
    static int Alive(World server, long key)
    {
        if (server == null || !server.IsCreated) return -1;
        var em = server.EntityManager;
        var e = new Entity { Index = RetreatLoop.Idx(key), Version = (int)(uint)key };
        if (!em.Exists(e)) return 0;
        if (!em.HasComponent<HealthCD>(e)) return -1;
        return em.GetComponentData<HealthCD>(e).health > 0 ? 1 : 0;
    }
}
