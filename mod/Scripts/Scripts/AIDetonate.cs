// AIDetonate — 폭발 벽 '한 번 치고 물러나 터뜨리기' 1차 (2026-11-12, session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-11-채집스크립트/explosive-detonate-design.md 개정 2). Rules: Core/AIDetonateRules.cs.
//
// - DetonateSkill (TEST-ONLY /ai <member> detonate x y): judge -> walk to the stand -> chat warning -> one swing ->
//   walk out of the blast reach. From the first swing input the lock holds (no new skill, stops wait, no brain) until
//   the body stands safe; the blast zone then keeps every move out of the reach until the walls are gone or quiet.
// - DetProbeSkill (TEST-ONLY /ai <member> detprobe x y swing1|tap|side): one swing (or one input frame) and the
//   DETPROBE lines for 10 s: the wall's game data, the tile entity after the hit, walls vanishing, explosions, health.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIDetonate
{
    private sealed class State
    {
        // the lock (2-3)
        public bool Locked; public float LockAt; public int LockRun;
        public int RetreatRun;              // F2: the run of the skill whose own walk out is not filtered (0: none)
        public float LastHeldSkipLog;
        public readonly List<(int x, int y)> Remaining = new List<(int x, int y)>();   // the zone's walls not gone yet
        public readonly List<(string reason, bool hard)> Deferred = new List<(string, bool)>();
        public readonly Dictionary<string, float> RefusedLog = new Dictionary<string, float>();
        // the blast zone (2-2-5, 2-2-6)
        public bool ZoneOpen;
        public List<(int x, int y)> Cluster = new List<(int x, int y)>();
        public readonly Dictionary<(int x, int y), float> GoneAt = new Dictionary<(int x, int y), float>();
        public float FirstSwingAt, LastGoneAt, TWait, DSafe, LastCheck, LastBlockLog;
        public int2 E; public string Wall = ""; public int HpAtSwing = -1, HpMin = int.MaxValue, Explosions; public bool FirstDamageSeen;
        public string RetreatNote = "";
        // people seen over the last seconds (the approach check, 2-1-5)
        public readonly Dictionary<Entity, List<(float t, float x, float z)>> People = new Dictionary<Entity, List<(float, float, float)>>();
        public float LastPeopleSample;
        // the probe (1-1)
        public float ProbeUntil = -1f, ProbeLast, ProbeSwingAt = -1f; public int2 ProbeTarget; public string ProbeMode = "";
        public readonly Dictionary<(int x, int y), bool> ProbeWalls = new Dictionary<(int x, int y), bool>();
        public int ProbeHp = -1; public bool ProbeTileLogged;
        public readonly HashSet<Entity> ProbeExplosions = new HashSet<Entity>();
        // 2차 C3: the dodge (detonate2-design 2절)
        public string LockKind = "";        // who holds the lock: "detonate" (1차 DetonateSkill) or "dodge" (DodgeSkill)
        public float LockGuard;             // the dodge lock's breakdown guard (seconds after LockAt)
        public readonly Dictionary<int, (int starts, float last)> DodgeRec = new Dictionary<int, (int, float)>();   // per lit cluster id
        public readonly HashSet<string> DodgeLogged = new HashSet<string>();   // skip / give-up lines, once per cluster and why
        public readonly HashSet<int> Dodged = new HashSet<int>();              // lit clusters this character dodged (the brain wait)
        public bool Waiting, ZoneWaitOver;
        public float DropsFrom = -1f, DropsLast;
        public float BlastBlockAt = -99f;   // 검수 반영 4 (6): the last frame the blast move filter cut a step   // 2차 5-2: the items on the floor after the own blast (DETONATE drops)
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Detonate);
    private static State S => StateOf(AIAgent.Cur);

    internal static bool Locked => AIAgent.Cur != null && S.Locked;
    internal static bool ZoneOpen => AIAgent.Cur != null && S.ZoneOpen;
    // The public judge for another owner (설계 6 2차 전제: AIPlanner's StartNextStep and the Apply set path's step-1
    // check pass this tick while it is true): is this character's detonation lock on.
    public static bool LockedFor(AIAgent a) => a != null && StateOf(a).Locked;

    internal static void SetRetreatWalking(int run) { if (AIAgent.Cur != null) S.RetreatRun = run; }

    // ------------------------------------------------------------------ the lock

    internal static void Lock(int run, float now, string kind = "detonate", float guard = 0f)
    {
        var s = S;
        s.Locked = true; s.LockAt = now; s.LockRun = run; s.Deferred.Clear(); s.LockKind = kind; s.LockGuard = guard;
        AIBrain.BrainBlocked("detonate-lock", now);   // 결함 4: the brain tick does not run while locked (AIBrain.Tick); its first frame after closes a fight whose quiet the lock hid
        AIPlayerSpikeMod.Log($"DETONATE lock on{(kind == "dodge" ? " (dodge)" : "")}");
    }
    internal static bool LockedBy(int run) => AIAgent.Cur != null && S.Locked && S.LockRun == run;
    internal static void SetLockGuard(float guard) { if (AIAgent.Cur != null) S.LockGuard = guard; }

    internal static void Unlock(World server, Entity player, float now, string why)
    {
        var s = S;
        if (!s.Locked) return;
        s.Locked = false;
        AIPlayerSpikeMod.Log($"DETONATE lock off (까닭: {why}) after {now - s.LockAt:F2}s; deferred {s.Deferred.Count}");
        var d = new List<(string reason, bool hard)>(s.Deferred); s.Deferred.Clear();
        if (s.LockKind == "dodge")
        {
            // 2-5 (F2): the stops deferred under the dodge lock were for the skill the dodge already cut: dropped (their
            // other effects — goal cleared or changed, plan stopped, hold — were applied apart from the stop)
            if (d.Count > 0) AIPlayerSpikeMod.Log($"DODGE deferred-dropped {d.Count} [{string.Join(" | ", d.ConvertAll(x => x.reason))}]");
            return;
        }
        foreach (var x in d)
        {
            AIPlayerSpikeMod.Log($"DETONATE deferred stop applied: '{x.reason}' hard={x.hard}");
            AIBody.Stop(server, player, now, x.reason, x.hard);
        }
    }

    // AIBody.Stop: true = the stop waits for the lock's end (2-3). The AI leaving (AIPlayerSpikeMod.DisposeThinWorld) is
    // the exception: the lock and the zone close and the stop goes on.
    internal static bool DeferStop(World server, Entity player, float now, string reason, bool hard)
    {
        if (!Locked) return false;
        if (!string.IsNullOrEmpty(reason) && reason.StartsWith("AI leaving", StringComparison.Ordinal))
        {
            CloseZone(now, "aborted(AI 나감)");
            S.Locked = false;
            AIPlayerSpikeMod.Log("DETONATE lock off (까닭: left)");
            return false;
        }
        S.Deferred.Add((reason ?? "", hard));
        AIPlayerSpikeMod.Log($"DETONATE deferred '{reason}' hard={hard}");
        return true;
    }

    // AIBody.StartSkill: true = refused (2-3: refused, never queued).
    internal static bool RefuseStart(AISkill s, float now)
    {
        if (!Locked) return false;   // F2: a second detonate is refused too (it would cut the walk out)
        s.Status = SkillStatus.Failed; s.Reason = "시한 잠금(폭발 벽에서 물러나는 중)";
        var st = S;
        if (!st.RefusedLog.TryGetValue(s.Name ?? "", out float t) || now - t > 0.5f)
        {
            st.RefusedLog[s.Name ?? ""] = now;
            AIPlayerSpikeMod.Log($"DETONATE refused-start {s.Name}");
        }
        return true;
    }

    // ------------------------------------------------------------------ the zone

    internal static void OpenZone(World server, Entity player, List<(int x, int y)> cluster, int2 e, string wall, float dSafe, float tWait, float now)
    {
        var s = S;
        s.ZoneOpen = true; s.Cluster = new List<(int x, int y)>(cluster); s.GoneAt.Clear();
        s.Remaining.Clear(); s.Remaining.AddRange(cluster);
        s.FirstSwingAt = now; s.LastGoneAt = now; s.TWait = tWait; s.DSafe = dSafe; s.E = e; s.Wall = wall; s.LastCheck = 0f;
        s.HpAtSwing = Hp(server, player); s.HpMin = s.HpAtSwing; s.Explosions = 0; s.FirstDamageSeen = false; s.RetreatNote = ""; s.ZoneWaitOver = false;
        AIPlayerSpikeMod.Log($"DETONATE zone open E=({e.x},{e.y}) cluster={cluster.Count} dSafe={dSafe:F2} tWait={tWait:F1}");
    }

    internal static void NoteFirstDamage(bool seen) { if (AIAgent.Cur != null) S.FirstDamageSeen = seen; }
    internal static void CloseUnlit(float now) { if (AIAgent.Cur != null) CloseZone(now, "unlit"); }
    internal static void NoteRetreat(string note) { if (AIAgent.Cur != null) S.RetreatNote = note ?? ""; }

    private static void CloseZone(float now, string result)
    {
        var s = S;
        if (!s.ZoneOpen) return;
        s.ZoneOpen = false;
        int hurt = s.HpAtSwing >= 0 && s.HpMin != int.MaxValue ? Math.Max(0, s.HpAtSwing - s.HpMin) : -1;
        string times = "";
        foreach (var kv in s.GoneAt) times += $" ({kv.Key.x},{kv.Key.y})+{kv.Value - s.FirstSwingAt:F2}s";
        AIPlayerSpikeMod.Log($"DETONATE end result={result} gone={s.GoneAt.Count}/{s.Cluster.Count} hurt={hurt} explosions={s.Explosions} firstDamage={(s.FirstDamageSeen ? "seen" : "not-seen")} after {now - s.FirstSwingAt:F2}s from the first swing; gone at:{times}; {s.RetreatNote}");
        AIPlayerSpikeMod.Reply($"[폭발 벽] ({s.E.x},{s.E.y}) {result}: 무리 {s.Cluster.Count}개 중 {s.GoneAt.Count}개 사라짐, 받은 피해 {(hurt < 0 ? "?" : hurt.ToString())}, 첫 휘두름부터 {now - s.FirstSwingAt:F1}초", ChatKind.Status);
    }

    private static int Hp(World server, Entity player)
    {
        var em = server.EntityManager;
        return em.Exists(player) && em.HasComponent<HealthCD>(player) ? Math.Max(0, em.GetComponentData<HealthCD>(player).health) : -1;   // fix13: a down reads below 0 (L8 69 -> -21)
    }

    // Is (x,y) still an explosive wall (the cached tileset answer of AIVitals.ExplosiveWall).
    internal static bool ExplosiveAt(World server, AITileReader tr, (int x, int y) c, float now)
    {
        if (!tr.HasWall(new int2(c.x, c.y), out TileCD w, out _, out _)) return false;
        return AIVitals.ExplosiveWall(server, w.tileset, now) != "";
    }

    // 레일 보호 검수 H1: mining the explosive wall at e (MineSkill.Start: a mine choice, a dig's tunnel child) would blow it up
    // with a rail in reach: the rail reason ("rail: …"), else null. The cluster and reach as the judge's (radius from the
    // game data, at least the measured 2.0; AIDetonateRules.RailInReach); a cell out of view is read too (the tile map).
    internal static string MineRail(World server, int2 e, float now)
    {
        var tr = new AITileReader(server);
        if (!ExplosiveAt(server, tr, (e.x, e.y), now)) return null;
        float radius = AIDetonateRules.DefaultRadius;
        var em = server.EntityManager;
        if (tr.HasWall(e, out TileCD w, out _, out _) && AIWallData.TryGet(server, w.tileset, out _, out _, out ObjectID obj))
        {
            var prefab = AIGameData.PrimaryPrefab(em, obj, 0);
            if (prefab != Entity.Null && em.HasComponent<IsExplosiveCD>(prefab))
            {
                var ix = em.GetComponentData<IsExplosiveCD>(prefab);
                var xp = AIGameData.PrimaryPrefab(em, ix.explosionID, 0);
                if (xp != Entity.Null && em.HasComponent<ExplosionCD>(xp)) { float r = em.GetComponentData<ExplosionCD>(xp).radius; if (r > 0.1f) radius = Math.Max(r, AIDetonateRules.DefaultRadius); }
            }
        }
        var cl = AIDetonateRules.Cluster((e.x, e.y), c => ExplosiveAt(server, tr, c, now), AIDetonateRules.RLink(radius), AIDetonateRules.ScanRadius, out _);
        if (!AIDetonateRules.RailInReach(cl, radius, t => AIRailRead.At(tr, new int2(t.x, t.y)), out var at, out float d)) return null;
        return AIDetonateRules.MineRailText((e.x, e.y), at, d, radius);
    }

    // Once per frame from AIBody.Tick (before the hold branch): the zone's watch and end, the lock's guards, the people
    // samples and the probe lines.
    internal static void Frame(World server, Entity player, float now)
    {
        if (AIAgent.Cur == null) return;
        var s = S;
        try
        {
            int hp = Hp(server, player);
            if (s.Locked && hp == 0) Unlock(server, player, now, "down");
            if (s.Locked && now - s.LockAt > (s.LockKind == "dodge" ? Math.Max(AIDetonateRules.FailSafe, s.LockGuard + 0.5f) : AIDetonateRules.FailSafe)) Unlock(server, player, now, "failsafe");
            if (s.Locked && AITestControl.Held && now - s.LastHeldSkipLog >= 0.5f) { s.LastHeldSkipLog = now; AIPlayerSpikeMod.Log("DETONATE held-skip (the hold waits for the lock's end)"); }
            bool running = AIBody.Current is DetonateSkill && AIBody.Current.Status == SkillStatus.Running;
            if ((running || s.ZoneOpen) && now - s.LastPeopleSample >= 0.25f) { s.LastPeopleSample = now; SamplePeople(server, player, now); }
            if (s.ZoneOpen)
            {
                if (hp >= 0 && hp < s.HpMin) { if (s.HpMin != int.MaxValue && hp < s.HpMin) AIPlayerSpikeMod.Log($"DETONATE hurt {s.HpMin}->{hp} at +{now - s.FirstSwingAt:F2}s"); s.HpMin = hp; }
                if (hp == 0) CloseZone(now, "down");
                else if (now - s.LastCheck >= 0.25f) ZoneCheck(server, player, now);
            }
            if (s.ProbeUntil > 0f) ProbeFrame(server, player, now);
            if (s.DropsFrom >= 0f) DropsFrame(server, now);
            // 2차 C2: the watch of lit walls (once for all characters; off with dodge.off)
            if (!AITestSwitches.DodgeOff) { AIBlastWatch.Update(server); DodgeFrame(server, player, now, hp); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("detonate: frame failed", e); }
    }

    private static void ZoneCheck(World server, Entity player, float now)
    {
        var s = S;
        s.LastCheck = now;
        var tr = new AITileReader(server);
        foreach (var c in s.Cluster)
        {
            if (s.GoneAt.ContainsKey(c)) continue;
            if (ExplosiveAt(server, tr, c, now)) continue;
            if (s.GoneAt.Count == 0) { s.DropsFrom = now; s.DropsLast = -1f; }   // 2차 5-2: the blast started
            s.GoneAt[c] = now; s.LastGoneAt = now; s.Remaining.Remove(c);
            AIPlayerSpikeMod.Log($"DETONATE gone ({c.x},{c.y}) at +{now - s.FirstSwingAt:F2}s");
        }
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ExplosionCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var p = em.GetComponentData<LocalTransform>(e).Position;
                float d = AIDetonateRules.MinDist(p.x, p.z, s.Cluster);
                if (d > 1.5f) continue;
                var x = em.GetComponentData<ExplosionCD>(e);
                if (!x.cameFromExplosive) continue;
                s.Explosions++;
                AIPlayerSpikeMod.Log($"DETONATE explosion at ({p.x:F1},{p.z:F1}) +{now - s.FirstSwingAt:F2}s r={x.radius:F1} dmg={x.damage} dealt={(x.hasDealtDamage ? 1 : 0)}");
            }
        var end = AIDetonateRules.EndState(s.Cluster.Count, s.GoneAt.Count, s.FirstSwingAt, s.LastGoneAt, now, s.TWait);
        if (end == AIDetonateRules.End.AllGone) CloseZone(now, "exploded");
        else if (end == AIDetonateRules.End.Quiet) CloseZone(now, s.GoneAt.Count > 0 ? "partly-exploded" : "not-exploded");
    }

    // AIBody.Tick, just before Emit (R2): while the zone is open a move that brings the body closer to a remaining wall
    // within its safe distance is cut to zero — whatever skill runs. DetonateSkill's own walk is not filtered.
    internal static float2 FilterMove(World server, Entity player, float2 move, float now)
    {
        if (AIAgent.Cur == null) return move;
        var s = S;
        if (math.lengthsq(move) < 1e-6f) return move;
        // 2차 2-2: the lit clusters of the watch too (any skill), unless dodge.off
        var groups = AITestSwitches.DodgeOff ? null : WatchGroups(null);
        if (!s.ZoneOpen && (groups == null || groups.Count == 0)) return move;
        // F2: only the walk out of the skill that lit it is free (not a second detonate, not the closing tail's walk)
        var cur = AIBody.Current;
        if (s.RetreatRun > 0 && cur != null && cur.Run == s.RetreatRun && cur.Status == SkillStatus.Running && !AIBody.TailRunning) return move;
        // 2차 2-2: the dodge's own walk is free
        if (cur is DodgeSkill && cur.Status == SkillStatus.Running && !AIBody.TailRunning) return move;
        float3 p = AIBody.Pos(server, player);
        float step = Math.Max(AIDetonateRules.FilterMinStep, AIBody.WalkSpeed * Time.deltaTime * 2f);
        string src = s.ZoneOpen && AIDetonateRules.BlocksMove(p.x, p.z, move.x, move.y, s.Remaining, s.DSafe, step) ? "own"
            : groups != null && AIDetonateRules.BlocksMove(p.x, p.z, move.x, move.y, groups, step) ? "watch" : null;
        if (src == null) return move;
        s.BlastBlockAt = now;
        if (now - s.LastBlockLog >= 0.5f)
        {
            s.LastBlockLog = now;
            AIPlayerSpikeMod.Log($"DETONATE zone-block {(AIBody.Current != null ? AIBody.Current.Name : "-")} dv=({move.x:F2},{move.y:F2}) at ({p.x:F2},{p.z:F2}) src={src}");
        }
        return float2.zero;
    }

    // ------------------------------------------------------------------ 2차 C3: the dodge (detonate2-design 2절)

    // The open lit clusters as groups (cells, safe distance); only: their ids (null: all)
    internal static List<AIDetonateRules.Group> WatchGroups(ICollection<int> only)
    {
        var l = new List<AIDetonateRules.Group>();
        foreach (var lit in AIBlastWatch.Open) if (only == null || only.Contains(lit.Id)) l.Add(new AIDetonateRules.Group { Cells = lit.Cluster, DSafe = lit.DSafe });
        return l;
    }

    // Once a frame after the watch (2-1, 2-2): a body within a lit cluster's safe distance starts the dodge, unless one
    // of the skips holds (in this order: off, down, its own DetonateSkill walking out of that cluster, the lock). A
    // cluster gets at most 3 restarts, 0.3 s apart (F2).
    private static void DodgeFrame(World server, Entity player, float now, int hp)
    {
        var s = S;
        var pos = AIBody.Pos(server, player);
        var inside = new List<AIBlastWatch.Lit>();
        var open = new HashSet<int>();
        foreach (var lit in AIBlastWatch.Open) { open.Add(lit.Id); if (lit.MinDist(pos.x, pos.z) < lit.DSafe) inside.Add(lit); }
        if (s.DodgeRec.Count > 0) foreach (var id in new List<int>(s.DodgeRec.Keys)) if (!open.Contains(id)) s.DodgeRec.Remove(id);
        if (inside.Count == 0) return;
        var cur = AIBody.Current;
        bool ownRetreat = s.Locked && s.LockKind == "detonate" && cur is DetonateSkill && cur.Run == s.LockRun && cur.Status == SkillStatus.Running;
        string skip = AIDetonateRules.DodgeSkip(false, hp == 0, ownRetreat, s.Locked);
        if (skip != "")
        {
            foreach (var lit in inside)
                if (s.DodgeLogged.Add($"{lit.Id}:{skip}")) AIPlayerSpikeMod.Log($"DODGE skip {skip} (무리 ({lit.L.x},{lit.L.y}){(skip == "locked" ? $", lock {s.LockKind}" : "")})");
            return;
        }
        var go = new List<AIBlastWatch.Lit>(); bool any = false;
        foreach (var lit in inside)
        {
            s.DodgeRec.TryGetValue(lit.Id, out var rec);
            var g = AIDetonateRules.DodgeAgain(rec.starts, now - rec.last);
            if (g == AIDetonateRules.DodgeGo.GiveUp) { if (s.DodgeLogged.Add($"{lit.Id}:give-up")) AIPlayerSpikeMod.Log($"DODGE give-up (무리 ({lit.L.x},{lit.L.y}) after {rec.starts - 1} restarts)"); continue; }
            go.Add(lit);
            if (g == AIDetonateRules.DodgeGo.Start) any = true;
        }
        if (!any) return;
        foreach (var lit in go)
        {
            s.DodgeRec.TryGetValue(lit.Id, out var rec);
            s.DodgeRec[lit.Id] = (rec.starts + 1, now);
            if (rec.starts > 0) AIPlayerSpikeMod.Log($"DODGE restart {rec.starts} (무리 ({lit.L.x},{lit.L.y}))");
        }
        string cut = cur != null && cur.Status == SkillStatus.Running ? cur.Name : "";
        // G6·R2: nothing chosen from the look before the blast is applied after it
        AIBrain.CancelPendingChoices("폭발 피하기");
        AIBrain.StepScriptDropPicks("폭발 피하기");
        AIBrain.RunExternalMoveCancel(() => AIBody.StartSkill(server, player, new DodgeSkill(go.ConvertAll(l => l.Id), go[0].L, cut), now));
    }

    // 검수 반영 4 (6), 반영 2 R-a: when the blast move filter last cut a step of this character (-99: never)
    internal static float BlastBlockAt => AIAgent.Cur != null ? S.BlastBlockAt : -99f;
    internal static bool Waiting => AIAgent.Cur != null && S.Waiting;
    internal static void NoteDodged(IEnumerable<int> ids) { if (AIAgent.Cur == null) return; foreach (var id in ids) S.Dodged.Add(id); }

    // 2-5 (F3, G9, R7): the brain's two doors (a script pick, a new call) wait while a cluster this character dodged, or
    // its own blast zone after the walk out, is open and it is out of combat; the wait ends at the close, the combat
    // mode, the self-defence episode or a down — once ended by one of the last three, not again for that area.
    internal static bool BrainWait(bool combat, bool selfDefence, bool down)
    {
        if (AIAgent.Cur == null) return false;
        var s = S;
        if (AITestSwitches.DodgeOff) s.Dodged.Clear();   // 검수 9: the watch stopped (dodge.off) — its old open clusters hold no wait
        bool dodgedOpen = false;
        if (s.Dodged.Count > 0) { foreach (var lit in AIBlastWatch.Open) if (s.Dodged.Contains(lit.Id)) { dodgedOpen = true; break; } if (!dodgedOpen) s.Dodged.Clear(); }
        bool area = dodgedOpen || s.ZoneOpen && !s.Locked && !s.ZoneWaitOver;
        string end = AIDetonateRules.BrainWaitEnd(area, combat, selfDefence, down);
        bool wait = end == "";
        if (!wait && area) { s.Dodged.Clear(); if (s.ZoneOpen) s.ZoneWaitOver = true; }
        if (wait != s.Waiting)
        {
            s.Waiting = wait;
            AIPlayerSpikeMod.Log($"DODGE brain-wait {(wait ? "on" : "off")} combat={(combat ? 1 : 0)}{(wait ? "" : " why=" + end)}");
        }
        return wait;
    }

    // ------------------------------------------------------------------ 2차 C5: the gather script's lighting (3절)

    private static float ReadExplosionRadius(EntityManager em, ObjectID wallObj, out bool ignoreExploding)
    {
        ignoreExploding = false;
        float radius = AIDetonateRules.DefaultRadius;
        var prefab = AIGameData.PrimaryPrefab(em, wallObj, 0);
        if (prefab != Entity.Null && em.HasComponent<IsExplosiveCD>(prefab))
        {
            var ix = em.GetComponentData<IsExplosiveCD>(prefab);
            ignoreExploding = ix.ignoreExploding;
            var xp = AIGameData.PrimaryPrefab(em, ix.explosionID, 0);
            if (xp != Entity.Null && em.HasComponent<ExplosionCD>(xp))
            {
                float r = em.GetComponentData<ExplosionCD>(xp).radius;
                if (r > 0.1f) radius = Math.Max(r, AIDetonateRules.DefaultRadius);
            }
        }
        return radius;
    }

    // The cheap preconditions of an Explosive dig row (S10: the judge runs only at the skill's start): the wall E is the
    // explosive wall nearest on the planned way (TunnelPlan.walls are in way order), no fight, health at least 70%, the
    // judge's tool conditions on its data (AIDetonateRules.ToolWhy: a carried mining tool whose net hit lowers it, one hit
    // does not break it, and it did not fail to light this wall in this run), the cluster known (R5: not overflowing the read square — its key would change with E).
    // clusterKey: "cluster:x,y" of the first of its sorted cells.
    internal static bool ScriptRow(World server, Entity player, TunnelPlan plan, AIObservation o, out int2 e, out string clusterKey, out string why)
    {
        e = default; clusterKey = ""; why = "";
        if (plan == null) { why = "길 없음"; return false; }
        if (plan.walls == null || plan.walls.Count == 0) { why = "길에 폭발 벽 없음"; return false; }
        var tr = new AITileReader(server);
        float rt = Time.realtimeSinceStartup;
        float3 pos = o != null ? o.pos : AIBody.Pos(server, player);
        bool found = false;
        bool firstWallIsExplosive = false;
        for (int wi = 0; wi < plan.walls.Count; wi++)
        {
            var w = plan.walls[wi];
            if (!AIVision.CanSee(pos, w.p))
            {
                if (wi == 0) return AIDetonateRules.ScriptRowPrecheck(false, true, false, false, false, false, out why);
                continue;
            }
            if (ExplosiveAt(server, tr, (w.p.x, w.p.y), rt))
            {
                e = w.p;
                found = true;
                firstWallIsExplosive = wi == 0;
                break;
            }
        }
        if (!found) { why = "길에 폭발 벽 없음"; return false; }
        if (firstWallIsExplosive && plan.fills != null && plan.fills.Count > 0 && plan.path != null)
        {
            int eIdx = plan.path.IndexOf(e);
            int fIdx = plan.path.IndexOf(plan.fills[0].p);
            if (eIdx >= 0 && fIdx >= 0 && fIdx < eIdx) firstWallIsExplosive = false;
        }
        if (!firstWallIsExplosive)
            return AIDetonateRules.ScriptRowPrecheck(true, false, false, false, false, false, out why);
        if (AIBrain.CombatModeOn || AIBrain.InCombatNow) { why = "전투 중"; return false; }
        if (o != null && o.maxHealth > 0 && (float)o.health / o.maxHealth < AIDetonateRules.HpMin) { why = "체력"; return false; }
        tr.Read(e, out var eCell);
        if (eCell.HasWall && eCell.HasImmune) { why = AIMapWhy.ImmuneWallReason; return false; }
        if (!eCell.HasWall || !AIWallData.TryGet(server, eCell.Wall.tileset, out int maxHp, out int red, out int maxPerHit, out int minPerHit, out ObjectID wallObj)) { why = "벽 자료 못 읽음"; return false; }
        float radius = ReadExplosionRadius(server.EntityManager, wallObj, out bool ignoreExploding);
        if (ignoreExploding) { why = "이 벽은 게임 자료상 폭발하지 않음(ignoreExploding)"; return false; }
        int th = AIWallData.TileEntityHealth(server, e);
        int hp = th >= 0 ? th : maxHp;
        bool has = PickTool(server, player, red, wallObj.ToString(), out int tslot, out ObjectID tid, out int tb);
        int gross = has ? AIHandCapabilities.Gross(AIMiningData.Bare, tb, AIBasePlan.LastingMining(server, player)) : 0;
        int tvar = has && AIInventory.Read(server, player, tslot, out var titem) ? titem.variation : 0;
        string tw = AIDetonateRules.ToolWhy(has, tid.ToString(), tvar, wallObj.ToString(), gross, red, maxPerHit, minPerHit, hp);
        if (tw != null) { why = tw; return false; }
        float rl = AIDetonateRules.RLink(radius), dSafe = AIDetonateRules.DSafe(radius);
        Func<(int x, int y), bool> cellInView = c => AIVision.CanSee(pos, new float2(c.x, c.y));
        var cl = AIDetonateRules.ClusterInView((e.x, e.y), cellInView, c => ExplosiveAt(server, tr, c, rt), rl, AIDetonateRules.ScanRadius, out bool overflow, out bool clusterOutOfView);
        if (overflow) { why = "무리가 읽은 범위 밖까지 이어짐"; return false; }
        bool perimeterInView = !clusterOutOfView && AIDetonateRules.ClusterPerimeterInView(cl, rl + 1f, cellInView);
        if (clusterOutOfView || !perimeterInView)
            return AIDetonateRules.ScriptRowPrecheck(true, true, false, false, clusterOutOfView, perimeterInView, out why);
        var placed = AIObjects.PlacedByPeopleInView(server, player);
        var craftable = AIObjects.Craftable(server, player);
        int br = (int)Math.Ceiling(rl + 1f);
        var checkedProt = new HashSet<int2>();
        foreach (var c in cl)
            for (int dx = -br; dx <= br; dx++)
                for (int dy = -br; dy <= br; dy++)
                {
                    var t = new int2(c.x + dx, c.y + dy);
                    if (AIDetonateRules.Dist(c, (t.x, t.y)) > rl + 1f || !checkedProt.Add(t)) continue;
                    if (AIRailRead.At(tr, t)) { why = $"폭발 범위 안에 레일 ({t.x},{t.y})이 있음"; return false; }
                    if (placed != null && placed.TryGetValue(t, out ObjectID pid)) { why = $"폭발 범위 안에 놓인 물체 {pid} ({t.x},{t.y})이 있음"; return false; }
                    if (BuiltWall(server, tr, t, craftable, out ObjectID wid)) { why = $"폭발 범위 안에 지은 벽 {wid} ({t.x},{t.y})이 있음"; return false; }
                    if (AIEdge.AnyIsInside(t)) { why = $"폭발 범위 안에 기지 안 칸 ({t.x},{t.y})이 있음"; return false; }
                    if (AIEdge.WallFact(t).Kind != default(EdgeWallKind)) { why = $"폭발 범위 안에 기지 테두리 ({t.x},{t.y})가 있음"; return false; }
                }
        var blocked = AIObjects.BlockedInView(server, player, out _);
        var shut = new HashSet<int2>();
        foreach (var d in AIEdge.ShutDoorsNear(server, e, AIDetonateRules.ScanRadius))
            if (cellInView((d.x, d.y))) shut.Add(d);
        var inCluster = new HashSet<(int x, int y)>(cl);
        var others = new List<(int x, int y)>();
        int sc = AIDetonateRules.ScanRadius;
        for (int dx = -sc; dx <= sc; dx++)
            for (int dy = -sc; dy <= sc; dy++)
            {
                var c = (e.x + dx, e.y + dy);
                if (!inCluster.Contains(c) && cellInView(c) && ExplosiveAt(server, tr, c, rt)) others.Add(c);
            }
        int ir = (int)Math.Ceiling(rl);
        Func<(int x, int y), bool> avoid = c =>
            !cellInView((c.x + ir, c.y)) || !cellInView((c.x - ir, c.y))
            || !cellInView((c.x, c.y + ir)) || !cellInView((c.x, c.y - ir))
            || (others.Count > 0 && AIDetonateRules.MinDist(c.x, c.y, others) < rl);
        int2 meTile = AIBody.TileOf(pos);
        int ePathIdx = plan.path != null ? plan.path.IndexOf(e) : -1;
        int2? pathPrev = ePathIdx > 0 ? (int2?)plan.path[ePathIdx - 1] : null;
        Func<(int x, int y), bool> standOk = c => cellInView(c) && AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, shut);
        bool looking = false;   // whether a stand can be walked to is still looked for
        var known = new Dictionary<string, bool>();   // the answers of this look
        Func<(int x, int y), bool> reachable = c =>
        {
            var t = new int2(c.x, c.y);
            if (math.all(meTile == t)) return true;
            if (pathPrev.HasValue && math.all(t == pathPrev.Value)) return true;
            string name = $"stand:{t.x},{t.y}";
            if (known.TryGetValue(name, out bool told)) return told;
            var way = AIBodyPlans.Connected(name, meTile, t, n => (AITravel.KnownWalkable(n) || AIEdge.PassDoorTile(n)) && !blocked.Contains(n) && (!shut.Contains(n) || AIEdge.PassDoorTile(n)));
            if (way.HasValue) known[name] = way.Value; else looking = true;
            return way == true;
        };
        Func<(int x, int y), bool> retreatWalkable = c =>
            cellInView(c) && AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, shut);
        bool hasRetreat = AIDetonateRules.PickStand(
            (e.x, e.y), standOk, reachable,
            c => AIDetonateRules.PickRetreat(c, retreatWalkable, cl, dSafe, AIDetonateRules.MaxRetreatTiles, avoid),
            pos.x, pos.z, out _, out _);
        if (looking && !hasRetreat) { why = "설 자리로 걸어갈 수 있는지 아직 살피는 중"; return false; }
        bool hasStand = hasRetreat;
        if (!hasStand)
        {
            foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
            {
                var n = e + d;
                if (standOk((n.x, n.y)) && reachable((n.x, n.y))) { hasStand = true; break; }
            }
        }
        if (!looking) foreach (var name in known.Keys) AIBodyPlans.SetNamed(name, null);   // used: asked anew at the next look
        if (!AIDetonateRules.ScriptRowPrecheck(true, firstWallIsExplosive, hasStand, hasRetreat, clusterOutOfView, perimeterInView, out why))
            return false;
        clusterKey = AIDetonateRules.ClusterKey(cl);
        return true;
    }

    // R6x's choice: the dig row's candidate becomes a detonate one at E (DetonateSkill's key = the row's DetonateKey)
    internal static AICandidate ScriptCandidate(AICandidate dig, string detonateKey, string clusterKey)
    {
        if (!GatherScriptState.KeyTile(detonateKey, out float x, out float y)) return dig;
        var e = new int2((int)x, (int)y);
        return new AICandidate { kind = "detonate", key = detonateKey, tile = e, value = dig.value, targetLabel = dig.targetLabel };
    }

    internal static string ScriptStale(World server, AICandidate c)
    {
        try
        {
            var tr = new AITileReader(server);
            tr.Read(c.tile, out var cell);
            if (cell.HasWall && cell.HasImmune) return AIMapWhy.ImmuneWallReason;
            return ExplosiveAt(server, tr, (c.tile.x, c.tile.y), Time.realtimeSinceStartup) ? null : $"({c.tile.x},{c.tile.y})에 폭발 벽이 이미 없음";
        }
        catch { return null; }
    }

    // 5-2 (G13): from the first wall gone of the own zone, for 3 s every 0.25 s, the items lying within 3 tiles of E
    private static void DropsFrame(World server, float now)
    {
        var s = S;
        if (s.DropsFrom < 0f || now - s.DropsLast < 0.25f) return;
        if (now - s.DropsFrom > 3f) { s.DropsFrom = -1f; return; }
        s.DropsLast = now;
        var em = server.EntityManager; var ids = new List<string>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var x in ents)
            {
                var p = em.GetComponentData<LocalTransform>(x).Position;
                if (math.distance(p.xz, new float2(s.E.x, s.E.y)) > 3f) continue;
                ids.Add(em.HasComponent<ObjectDataCD>(x) ? em.GetComponentData<ObjectDataCD>(x).objectID.ToString() : "?");
            }
        AIPlayerSpikeMod.Log($"DETONATE drops t=+{now - s.DropsFrom:F2} n={ids.Count} [{string.Join(" ", ids)}]");
    }

    // ------------------------------------------------------------------ people (M9·R4)

    private static void SamplePeople(World server, Entity player, float now)
    {
        var s = S;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || !em.HasComponent<LocalTransform>(e)) continue;
                var p = em.GetComponentData<LocalTransform>(e).Position;
                if (!s.People.TryGetValue(e, out var l)) { l = new List<(float, float, float)>(); s.People[e] = l; }
                l.Add((now, p.x, p.z));
                while (l.Count > 0 && now - l[0].t > 3f) l.RemoveAt(0);
            }
    }

    // Every PlayerGhost but this AI (the host, other players, other AI characters), read on the server (never the view,
    // never HostPosition's zero). Dist: to the nearest cluster wall; Approach: how much nearer than ~1 s ago.
    internal static void ReadPeople(World server, Entity player, List<(int x, int y)> cluster, float now, List<AIDetonateRules.Person> res)
    {
        var s = S;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player) continue;
                var who = new AIDetonateRules.Person { Name = AIPlayerSpikeMod.IsAiPlayer(e) ? "다른 AI 캐릭터" : "호스트(사람)" };
                if (!em.HasComponent<LocalTransform>(e)) { who.Read = false; res.Add(who); continue; }
                var p = em.GetComponentData<LocalTransform>(e).Position;
                who.Read = true; who.Dist = AIDetonateRules.MinDist(p.x, p.z, cluster);
                if (s.People.TryGetValue(e, out var l))
                    foreach (var smp in l)
                        if (now - smp.t >= AIDetonateRules.UnreadMinHistory)
                        {
                            float d0 = AIDetonateRules.MinDist(smp.x, smp.z, cluster);
                            who.Approach = d0 - who.Dist; who.HasHistory = true;
                        }
                res.Add(who);
            }
    }

    // ------------------------------------------------------------------ the judge's reading (2-1)

    internal sealed class Plan
    {
        public int2 E; public string Wall = ""; public int WallHp = -1, WallMaxHp; public float Radius = AIDetonateRules.DefaultRadius;
        // the tool the judge priced the hit with (the hit must be swung with this one: its id and variation), the wall's reduction
        public ObjectID Tool; public int ToolVariation, WallRed;
        public List<(int x, int y)> Cluster = new List<(int x, int y)>();
        public (int x, int y) Stand; public List<(int x, int y)> Retreat;
        public readonly AIDetonateRules.Facts F = new AIDetonateRules.Facts();
        public string RadiusFrom = "기본값";
    }

    // Reads every fact of the judge for a hit on e. atStand: the AI stands at plan.Stand already (the second look: the
    // stand and its way are kept, the approach of people is checked).
    internal static bool Judge(World server, Entity player, int2 e, float now, Plan keep, out Plan planOut, out string why)
    {
        var plan = keep ?? new Plan { E = e };
        planOut = plan;
        var f = plan.F;
        f.People.Clear();
        var em = server.EntityManager;
        var tr = new AITileReader(server);
        float3 pos = AIBody.Pos(server, player);
        var ec = (e.x, e.y);
        // the wall
        f.Explosive = false; f.IgnoreExploding = false;
        int wallRed = 0, wallMax = 0, wallMin = 0;
        if (!AIVision.CanSee(pos, e) && AITravel.MapWhy(e) == AIMapWhy.ImmuneWall)
        {
            why = "마지막 관측에서 게임 보호(피해 면역) 벽으로 기록됨(시야 밖 현재 상태 미확인 — 인근 열린 칸으로 이동해 재확인 필요)";
            return false;
        }
        tr.Read(e, out var wallCell);
        if (AIVision.CanSee(pos, e) && wallCell.HasWall && wallCell.HasImmune) { why = AIMapWhy.ImmuneWallReason; return false; }
        if (wallCell.HasWall && AIWallData.TryGet(server, wallCell.Wall.tileset, out int maxHp, out wallRed, out wallMax, out wallMin, out ObjectID obj))
        {
            plan.Wall = obj.ToString();
            var prefab = AIGameData.PrimaryPrefab(em, obj, 0);
            if (prefab != Entity.Null && em.HasComponent<IsExplosiveCD>(prefab))
            {
                var ix = em.GetComponentData<IsExplosiveCD>(prefab);
                f.Explosive = true; f.IgnoreExploding = ix.ignoreExploding;
                var xp = AIGameData.PrimaryPrefab(em, ix.explosionID, 0);
                if (xp != Entity.Null && em.HasComponent<ExplosionCD>(xp)) { float r = em.GetComponentData<ExplosionCD>(xp).radius; if (r > 0.1f) { plan.Radius = Math.Max(r, AIDetonateRules.DefaultRadius); plan.RadiusFrom = $"게임 자료({ix.explosionID}) {r:F1}, 측정 2.0보다 작으면 2.0"; } }
            }
            int th = AIWallData.TileEntityHealth(server, e);
            plan.WallHp = th >= 0 ? th : maxHp; plan.WallMaxHp = maxHp;
        }
        f.Radius = plan.Radius;
        f.WallHp = plan.WallHp;
        f.WallReduction = wallRed; f.WallMaxPerHit = wallMax; f.WallMinPerHit = wallMin; f.WallId = plan.Wall; plan.WallRed = wallRed;
        float rl = AIDetonateRules.RLink(plan.Radius), dSafe = AIDetonateRules.DSafe(plan.Radius);
        if (!f.Explosive || f.IgnoreExploding) { AIDetonateRules.Judge(f, out why); return false; }
        // the cluster and the other clusters near it (their reach is no way back, D8)
        plan.Cluster = AIDetonateRules.Cluster(ec, c => ExplosiveAt(server, tr, c, now), rl, AIDetonateRules.ScanRadius, out bool overflow);
        f.ClusterCount = plan.Cluster.Count; f.ClusterOverflow = overflow;
        var inCluster = new HashSet<(int x, int y)>(plan.Cluster);
        var others = new List<(int x, int y)>();
        int sc = AIDetonateRules.ScanRadius;
        for (int dx = -sc; dx <= sc; dx++)
            for (int dy = -sc; dy <= sc; dy++)
            {
                var c = (e.x + dx, e.y + dy);
                if (!inCluster.Contains(c) && ExplosiveAt(server, tr, c, now)) others.Add(c);
            }
        HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var shut = AIEdge.ShutDoorsNear(server, e, 30);
        Func<(int x, int y), bool> walkable = c => AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, shut);
        Func<(int x, int y), bool> avoid = c => others.Count > 0 && AIDetonateRules.MinDist(c.x, c.y, others) < rl;
        if (keep == null)
        {
            var cl = plan.Cluster;
            f.StandFound = AIDetonateRules.PickStand(ec, walkable,
                c => {
                    var me = AIBody.TileOf(pos); if (me.x == c.x && me.y == c.y) return true;
                    return AITunnel.Plan(server, player, new int2(c.x, c.y), out _, walkOnly: true) != null;
                },
                c => AIDetonateRules.PickRetreat(c, walkable, cl, dSafe, AIDetonateRules.MaxRetreatTiles, avoid),
                pos.x, pos.z, out var stand, out var retreat);
            plan.Stand = stand; plan.Retreat = retreat;
            f.RetreatFound = f.StandFound;
            if (!f.StandFound)
            {
                // the reason: no stand at all, or stands without a way back
                bool anyStand = false;
                foreach (var d in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) }) if (walkable((e.x + d.Item1, e.y + d.Item2))) anyStand = true;
                f.StandFound = anyStand; f.RetreatFound = false;
            }
        }
        else
        {
            // at the stand: the way back again from the cells now (a cell taken since is no way)
            plan.Retreat = AIDetonateRules.PickRetreat(plan.Stand, walkable, plan.Cluster, dSafe, AIDetonateRules.MaxRetreatTiles, avoid);
            f.StandFound = true; f.RetreatFound = plan.Retreat != null;
        }
        f.RetreatTiles = plan.Retreat != null ? plan.Retreat.Count : -1;
        // people
        f.CheckApproach = keep != null;
        ReadPeople(server, player, plan.Cluster, now, f.People);
        // placed objects and base cells within reach + 1 of the cluster (S2)
        // F4: every checked cell must be in view (a cell out of view is not known: refused)
        // 2차 C1 (4-2): objects people placed (PlacedByPeopleInView: chests, stations, doors, anything someone can make,
        // crops on tilled ground — not mushrooms, fish, dig spots or fireflies) and built walls (a wall whose id someone
        // can make) within reach + 1 of the cluster
        f.BaseNearest = -1f; f.BaseWhat = ""; f.BaseOutOfView = false; f.RailNearest = -1f;
        Dictionary<int2, ObjectID> placed; try { placed = AIObjects.PlacedByPeopleInView(server, player); } catch { placed = null; f.BaseOutOfView = true; }
        HashSet<ObjectID> craftable; try { craftable = AIObjects.Craftable(server, player); } catch { craftable = new HashSet<ObjectID>(); }
        int br = (int)Math.Ceiling(rl + 1f);
        foreach (var c in plan.Cluster)
            for (int dx = -br; dx <= br; dx++)
                for (int dy = -br; dy <= br; dy++)
                {
                    var t = new int2(c.x + dx, c.y + dy);
                    if (AIDetonateRules.Dist(c, (t.x, t.y)) > rl + 1f) continue;
                    if (!AIVision.CanSee(pos, new float2(t.x, t.y))) { f.BaseOutOfView = true; continue; }
                    // 레일 보호 (조각 R, design-s4.md 14.3 2번): a rail cell (any layer) in reach + 1 refuses the hit wherever it is
                    if (AIRailRead.At(tr, t))
                    {
                        float dr = AIDetonateRules.Dist(c, (t.x, t.y));
                        if (f.RailNearest < 0f || dr < f.RailNearest) { f.RailNearest = dr; f.RailX = t.x; f.RailY = t.y; }
                    }
                    string what = placed != null && placed.TryGetValue(t, out ObjectID pid) ? $"놓인 물체 {pid}"
                        : BuiltWall(server, tr, t, craftable, out ObjectID wid) ? $"지은 벽 {wid}"
                        : AIEdge.AnyIsInside(t) ? "기지 안 칸" : AIEdge.WallFact(t).Kind != default(EdgeWallKind) ? "기지 테두리" : null;
                    if (what == null) continue;
                    float d = AIDetonateRules.Dist(c, (t.x, t.y));
                    if (f.BaseNearest < 0f || d < f.BaseNearest) { f.BaseNearest = d; f.BaseWhat = what + $" ({t.x},{t.y})"; }
                }
        // enemies and health (S1)
        var o = AIObservation.Take(server, player, false);
        f.EnemyNearest = -1f;
        foreach (var en in o.enemies)
        {
            float d = math.distance(en.pos.xz, pos.xz);
            d = Math.Min(d, AIDetonateRules.Dist(en.pos.x, en.pos.z, plan.Stand));
            if (plan.Retreat != null) d = Math.Min(d, AIDetonateRules.MinDist(en.pos.x, en.pos.z, plan.Retreat));
            if (f.EnemyNearest < 0f || d < f.EnemyNearest) f.EnemyNearest = d;
        }
        f.InCombat = AIBrain.CombatModeOn || AIBrain.InCombatNow;
        f.HpFrac = o.maxHealth > 0 ? (float)o.health / o.maxHealth : 1f;
        // the tool: the best carried mining tool for this wall and its estimated gross hit (base + its bonus + the lasting bonus);
        // the net hit is f.ToolHit (through the wall's reduction and per-hit bounds)
        f.ToolFound = PickTool(server, player, f.WallReduction, plan.Wall, out int toolSlot, out ObjectID tool, out int bonus);
        f.ToolId = f.ToolFound ? tool.ToString() : "";
        f.ToolGross = f.ToolFound ? AIHandCapabilities.Gross(AIMiningData.Bare, bonus, AIBasePlan.LastingMining(server, player)) : 0;
        plan.Tool = f.ToolFound ? tool : ObjectID.None; plan.ToolVariation = f.ToolFound && AIInventory.Read(server, player, toolSlot, out var toolItem) ? toolItem.variation : 0;
        f.ToolVariation = plan.ToolVariation;
        bool ok = AIDetonateRules.Judge(f, out why);
        AIPlayerSpikeMod.Log($"DETONATE judge {(ok ? "ok" : "no " + why)} E=({e.x},{e.y}) wall={plan.Wall} hp={plan.WallHp} R={plan.Radius:F1}({plan.RadiusFrom}) cluster={plan.Cluster.Count}{(overflow ? "+" : "")} stand=({plan.Stand.x},{plan.Stand.y}) retreat={(plan.Retreat == null ? "none" : plan.Retreat.Count + " tiles")} others={others.Count} people=[{PeopleText(f.People)}] base={(f.BaseNearest < 0 ? "-" : f.BaseNearest.ToString("F1") + " " + f.BaseWhat)} rail={(f.RailNearest < 0 ? "-" : $"({f.RailX},{f.RailY}) " + AIFmt.F(f.RailNearest, 1))} enemy={f.EnemyNearest:F1} combat={f.InCombat} hp={f.HpFrac * 100:F0}% tool={f.ToolId} variation={plan.ToolVariation} bonus={bonus} gross={f.ToolGross} red={f.WallReduction} max={f.WallMaxPerHit} min={f.WallMinPerHit} net={f.ToolHit}");
        return ok;
    }

    // The best carried mining tool for this wall leaving out the ones that did not light it in this run (AIDetonateRules.Unlit);
    // when only those are carried, the best of them (the judge then refuses it as unlit).
    private static bool PickTool(World server, Entity player, int red, string wall, out int slot, out ObjectID id, out int bonus)
        => AIBody.BestMiningFor(server, player, red, out slot, out id, out bonus, (o, v) => AIDetonateRules.Unlit(o.ToString(), v, wall))
            || AIBody.BestMiningFor(server, player, red, out slot, out id, out bonus);

    // 2차 C1 (G11): a wall tile whose id someone can make is a built wall (natural walls — dirt, stone, ore, explosive —
    // are not made by any recipe; 추정, live D5 d)
    private static bool BuiltWall(World server, AITileReader tr, int2 t, HashSet<ObjectID> craftable, out ObjectID obj)
    {
        obj = ObjectID.None;
        if (!tr.HasWall(t, out TileCD w, out _, out _) || !AIWallData.TryGet(server, w.tileset, out _, out _, out obj)) return false;
        return obj != ObjectID.None && craftable.Contains(obj);
    }

    private static string PeopleText(List<AIDetonateRules.Person> l)
    {
        var sb = new StringBuilder();
        foreach (var p in l) sb.Append(sb.Length > 0 ? "; " : "").Append(p.Name).Append(p.Read ? $" {p.Dist:F1}칸" : " 못 읽음").Append(p.HasHistory ? $" 접근 {p.Approach:F1}" : "");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ the probe (1-1, D0)

    // tool / bonus / red / lasting / est / max / net: the mining tool the probe swings, its bonus, the target wall's reduction, the
    // member's lasting mining bonus, the hit less the reduction, the wall's maxDamagePerHit (0: no cap) and the net hit through
    // the wall's DamageReductionCD — logged on the start line beside the per-hit tileHp lines
    internal static void StartProbe(World server, Entity player, int2 target, string mode, float now, ObjectID tool, int variation, int bonus, int red, int lasting, int est, int maxPerHit, int net)
    {
        var s = S;
        s.ProbeUntil = now + 10f; s.ProbeLast = 0f; s.ProbeTarget = target; s.ProbeMode = mode; s.ProbeSwingAt = -1f;
        s.ProbeWalls.Clear(); s.ProbeExplosions.Clear(); s.ProbeHp = Hp(server, player); s.ProbeTileLogged = false;
        var tr = new AITileReader(server);
        for (int dx = -5; dx <= 5; dx++) for (int dy = -5; dy <= 5; dy++) { var c = (target.x + dx, target.y + dy); if (ExplosiveAt(server, tr, c, now)) s.ProbeWalls[c] = true; }
        var em = server.EntityManager;
        var sb = new StringBuilder($"DETPROBE start mode={mode} target=({target.x},{target.y}) tool={tool} variation={variation} bonus={bonus} red={red} lasting={lasting} est={est} max={maxPerHit} net={net} explosive walls within 5: {s.ProbeWalls.Count} [");
        foreach (var kv in s.ProbeWalls) sb.Append($"({kv.Key.x},{kv.Key.y}) ");
        sb.Append("]");
        // the explosive wall's prefab data (the target or the nearest explosive wall)
        foreach (var kv in s.ProbeWalls)
        {
            if (!tr.HasWall(new int2(kv.Key.x, kv.Key.y), out TileCD w, out _, out _) || !AIWallData.TryGet(server, w.tileset, out int mh, out int wr, out ObjectID obj)) continue;
            var prefab = AIGameData.PrimaryPrefab(em, obj, 0);
            sb.Append($" | wall {obj} maxHp {mh} reduction {wr}");
            if (prefab != Entity.Null)
            {
                if (em.HasComponent<IsExplosiveCD>(prefab)) { var ix = em.GetComponentData<IsExplosiveCD>(prefab); sb.Append($" IsExplosiveCD{{damage {ix.damage} tileDamage {ix.tileDamage} explosionID {ix.explosionID} ignore {ix.ignoreExploding} killedByAnother {ix.wasKilledByAnotherExplosive}}}");
                    var xp = AIGameData.PrimaryPrefab(em, ix.explosionID, 0);
                    if (xp != Entity.Null && em.HasComponent<ExplosionCD>(xp)) { var x = em.GetComponentData<ExplosionCD>(xp); sb.Append($" explosion prefab ExplosionCD{{radius {x.radius} damage {x.damage} tileDamage {x.tileDamage} delayTimer {x.delayTimer}}}"); }
                }
                if (em.HasComponent<ExplodeStateCD>(prefab)) { var es = em.GetComponentData<ExplodeStateCD>(prefab); sb.Append($" ExplodeStateCD{{distanceToExplode {es.distanceToExplode} anticipationDuration {es.anticipationDuration} minHealthRatioToExplode {es.minHealthRatioToExplode} internalState {es.internalState}}}"); }
                else sb.Append(" ExplodeStateCD none on the prefab");
            }
            break;
        }
        AIPlayerSpikeMod.Log(sb.ToString());
    }

    internal static void NoteProbeSwing(float now) { if (AIAgent.Cur != null) { S.ProbeSwingAt = now; AIPlayerSpikeMod.Log($"DETPROBE swing input t={now:F2}"); } }

    private static void ProbeFrame(World server, Entity player, float now)
    {
        var s = S;
        if (now > s.ProbeUntil) { s.ProbeUntil = -1f; AIPlayerSpikeMod.Log("DETPROBE end"); return; }
        if (now - s.ProbeLast < 0.1f) return;
        s.ProbeLast = now;
        float rel = s.ProbeSwingAt > 0f ? now - s.ProbeSwingAt : -1f;
        var em = server.EntityManager;
        var tr = new AITileReader(server);
        var pos = AIBody.Pos(server, player);
        int hp = Hp(server, player);
        int tileHp = AIWallData.TileEntityHealth(server, s.ProbeTarget);
        var sb = new StringBuilder($"DETPROBE t+{rel:F2} ai=({pos.x:F2},{pos.z:F2}) hp={hp}{(hp != s.ProbeHp ? $" (was {s.ProbeHp})" : "")} tileHp={tileHp}");
        s.ProbeHp = hp;
        var keys = new List<(int x, int y)>(s.ProbeWalls.Keys);
        foreach (var c in keys)
        {
            if (!s.ProbeWalls[c]) continue;
            if (ExplosiveAt(server, tr, c, now)) continue;
            s.ProbeWalls[c] = false;
            sb.Append($" | GONE ({c.x},{c.y}) d={AIDetonateRules.Dist(pos.x, pos.z, c):F2}");
        }
        // the tile entity of the explosive walls near the target (made by the first hit): its components once, its explode state each line
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (!s.ProbeWalls.ContainsKey((t.x, t.y)) && !(t.x == s.ProbeTarget.x && t.y == s.ProbeTarget.y)) continue;
                if (!s.ProbeTileLogged)
                {
                    var types = em.GetComponentTypes(e, Allocator.Temp);
                    var names = new List<string>();
                    foreach (var ct in types) names.Add(ct.GetManagedType()?.Name ?? ct.ToString());
                    types.Dispose();
                    sb.Append($" | tile entity ({t.x},{t.y}) components [{string.Join(",", names)}]");
                    s.ProbeTileLogged = true;
                }
                if (em.HasComponent<ExplodeStateCD>(e)) { var es = em.GetComponentData<ExplodeStateCD>(e); sb.Append($" | ({t.x},{t.y}) ExplodeStateCD state {es.internalState} anticipation {es.anticipationDuration} ratio {es.minHealthRatioToExplode} timer {es.internalTimer}"); }
                if (em.HasComponent<HealthCD>(e)) sb.Append($" | ({t.x},{t.y}) tile hp {em.GetComponentData<HealthCD>(e).health}");
            }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ExplosionCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var p = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(p.xz, new float2(s.ProbeTarget.x, s.ProbeTarget.y)) > 8f) continue;
                var x = em.GetComponentData<ExplosionCD>(e);
                bool first = s.ProbeExplosions.Add(e);
                sb.Append($" | {(first ? "NEW " : "")}ExplosionCD at ({p.x:F1},{p.z:F1}) r={x.radius:F1} dmg={x.damage} tileDmg={x.tileDamage} delay={x.delayTimer} dealt={(x.hasDealtDamage ? 1 : 0)} fromExplosive={(x.cameFromExplosive ? 1 : 0)} aiDist={math.distance(p.xz, pos.xz):F2}");
            }
        AIPlayerSpikeMod.Log(sb.ToString());
    }
}

// 폭발 벽 2차 C2 (detonate2-design 1-1): the watch of lit explosive walls, once for every character. A wall whose tile
// entity's ExplodeStateCD is in state 1 (the warning) opens a 'lit cluster': the cluster of 1차 (Cluster, R_link) with
// its chain depth, the time left read from the game's timer (else estimated), the expected last blast, and its end
// (all gone + 0.6 s, or quiet for T_wait; R4: not quiet while the lit wall's timer still runs). A closed wall is not
// opened again until state 0 was seen there or the entity changed (G2, 60 s). Read every 0.1 s of the server clock, at
// most once a frame; emptied when the world changes (AIMemory.Ensure). Off with dodge.off (2-8).
public static class AIBlastWatch
{
    public sealed class Lit
    {
        public int Id; public (int x, int y) L; public int EntIndex, EntVersion;
        public List<(int x, int y)> Cluster = new List<(int x, int y)>(); public bool Overflow; public int Hops;
        public string Kind = ""; public float R = AIDetonateRules.DefaultRadius, DSafe, Ant, TWait;
        public double FirstSeen, LeftAt, LastGone; public float Left, LeftFirst; public bool LeftRead, TimerRunning;
        public float LitWithin = -1f;        // fix13: world seconds from the watch's last read to first sight (-1: not known)
        public bool Skew;                    // fix13: a timer read was under what can be left (another clock) — the estimate was used
        public double ExpectedEnd;
        public readonly Dictionary<(int x, int y), double> GoneAt = new Dictionary<(int x, int y), double>();
        public bool Open = true; public double ClosedAt;
        public string By = "", ByHow = "";   // who lit it (the one that hit it: a name, "" not known)
        public bool BySure;                  // 검수 반영 3: By is the AI whose own swing hit that cell (not the one body next to it)
        public (float x, float y) OverflowDir;   // 검수 반영 4 (2-4): the side the cluster goes on past the read square ((0,0): none)
        public float LeftNow(double now) => Math.Max(0f, Left - (float)(now - LeftAt));
        public bool Has((int x, int y) c) => Cluster.Contains(c);
        public float MinDist(float x, float y) => AIDetonateRules.MinDist(x, y, Cluster);
    }
    private sealed class Closed { public int EntIndex, EntVersion; public double At; public bool SawZero; }

    private static readonly List<Lit> _lits = new List<Lit>();          // open ones and those closed within RecentKeep
    private static readonly Dictionary<(int x, int y), Closed> _closed = new Dictionary<(int x, int y), Closed>();
    private static readonly HashSet<long> _preLogged = new HashSet<long>();
    private static HashSet<(int x, int y)> _litLast = new HashSet<(int x, int y)>();   // fix13: the cells lit at the last read (a wall lit then is no fresh sight)
    private static readonly Dictionary<(int x, int y), (string name, double at)> _hitters = new Dictionary<(int x, int y), (string, double)>();
    private static readonly Dictionary<int, (float r, float ant)> _kinds = new Dictionary<int, (float, float)>();
    private static int _frame = -1, _seq; private static double _last = -1; private static World _world;
    public const float RecentKeep = 20f;   // closed clusters kept for the cause of a down (who lit it)

    public static IEnumerable<Lit> Open { get { foreach (var l in _lits) if (l.Open) yield return l; } }
    public static double Now(World server) { try { return server.Time.ElapsedTime; } catch { return Time.realtimeSinceStartup; } }

    // fix13 (13판 L8 결함 1): the clock the game starts and tests ExplodeStateCD.internalTimer with — the server simulation
    // group's time, NetworkTime.ElapsedNetworkTime (internal; read by reflection), else server tick / tick rate, else the
    // world clock. World.Time.ElapsedTime read here (outside the group) runs ahead of it after long frames (Core
    // AIDetonateRules.SimSeconds). how: net | tick | world.
    private static System.Reflection.FieldInfo _netElapsed; private static bool _netTried;
    public static double SimNow(World server, out string how)
    {
        how = "world";
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var nt = q.GetSingleton<Unity.NetCode.NetworkTime>();
                    if (!_netTried) { _netTried = true; try { _netElapsed = typeof(Unity.NetCode.NetworkTime).GetField("ElapsedNetworkTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public); } catch { _netElapsed = null; } }
                    if (_netElapsed != null && _netElapsed.GetValue(nt) is double d && d > 0.0) { how = "net"; return d; }
                    if (nt.ServerTick.IsValid)
                        using (var q2 = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.ClientServerTickRate>()))
                            if (q2.CalculateEntityCount() == 1)
                            {
                                var r = q2.GetSingleton<Unity.NetCode.ClientServerTickRate>(); r.ResolveDefaults();
                                double s = AIDetonateRules.SimSeconds(nt.ServerTick.TickIndexForValidTick, r.SimulationTickRate);
                                if (s > 0.0) { how = "tick"; return s; }
                            }
                }
            }
        }
        catch { how = "world"; }
        return Now(server);
    }
    private static string _clock = "world"; private static double _lag;

    // another world (AIMemory.Ensure): nothing of the last one is kept (its entities and cells mean nothing here)
    public static void Clear() { _lits.Clear(); _closed.Clear(); _preLogged.Clear(); _litLast.Clear(); _hitters.Clear(); _kinds.Clear(); _frame = -1; _last = -1; _world = null; }

    // the one that hits a wall (DetonateSkill / DetProbeSkill swing): a lit wall seen within 3 s at that cell is theirs
    public static void NoteHitter((int x, int y) cell, string name, World server) { _hitters[cell] = (name ?? "", Now(server)); }

    // Who lit the cluster a gone wall at c belonged to ("" not known; null: in no cluster seen lit)
    public static string ByOf((int x, int y) c)
    {
        for (int i = _lits.Count - 1; i >= 0; i--) if (_lits[i].Has(c)) return _lits[i].By ?? "";
        return null;
    }

    public static void Update(World server)
    {
        if (!ReferenceEquals(server, _world)) { Clear(); _world = server; }
        if (Time.frameCount == _frame) return;
        double now = Now(server);
        if (_last >= 0 && now - _last < AIDetonateRules.WatchEvery && now >= _last) return;
        float sinceLastRead = _last >= 0 && now >= _last ? (float)(now - _last) : -1f;   // fix13: a wall new now was lit within this
        _frame = Time.frameCount; _last = now;
        double simNow = SimNow(server, out _clock); _lag = now - simNow;   // fix13: the timer's own clock (world − simulation: _lag)
        var em = server.EntityManager;
        var tr = new AITileReader(server);
        float rt = Time.realtimeSinceStartup;
        var litNow = new Dictionary<(int x, int y), (Entity e, float left, bool running, float ant)>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ExplodeStateCD>(), ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var es = em.GetComponentData<ExplodeStateCD>(e);
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                var c = (t.x, t.y);
                int state = (int)es.internalState;
                if (state == 0)
                {
                    if (_closed.TryGetValue(c, out var cl)) cl.SawZero = true;
                    // G4: a hit wall not lit (d0a 159): one line, for the record only
                    if (em.HasComponent<HealthCD>(e))
                    {
                        int hp = em.GetComponentData<HealthCD>(e).health;
                        var tc = em.GetComponentData<TileCD>(e);
                        if (AIWallData.TryGet(server, tc.tileset, out int maxHp, out _, out _) && hp < maxHp && _preLogged.Add(((long)e.Index << 32) | (uint)e.Version))
                            AIPlayerSpikeMod.Log($"BLAST pre ({c.Item1},{c.Item2}) hp={hp}/{maxHp}");
                    }
                    continue;
                }
                if (state != 1) continue;
                float left = -1f; bool running = false;
                try { running = es.internalTimer.isRunning; if (running) left = (float)es.internalTimer.GetRemainingTime(simNow); } catch { running = false; left = -1f; }
                litNow[c] = (e, left, running, es.anticipationDuration);
            }
        // the open clusters: the lit wall's timer, walls gone, the end
        foreach (var l in _lits)
        {
            if (!l.Open) continue;
            float since = (float)(now - l.FirstSeen);
            if (litNow.TryGetValue(l.L, out var lw))
            {
                l.Left = AIDetonateRules.BlastLeft(lw.left >= 0f, lw.running, lw.left, l.Ant, since, l.LitWithin, out l.LeftRead, out bool skew); l.LeftAt = now; l.TimerRunning = l.LeftRead && l.Left > 0f;   // 검수 반영 1: only a value that passed R1 (not the raw timer)
                if (skew && !l.Skew) { l.Skew = true; AIPlayerSpikeMod.Log($"BLAST skew ({l.L.x},{l.L.y}) read {lw.left:F2} under {l.Ant - since - l.LitWithin:F2} that can be left; the estimate {l.Left:F2} (clock={_clock} lag={_lag:F2})"); }
                l.ExpectedEnd = Math.Max(l.ExpectedEnd, now + AIDetonateRules.ExpectedAfter(AIDetonateRules.EndLeft(l.Left, l.Ant, since), l.Hops));
            }
            else l.TimerRunning = false;
            foreach (var c in l.Cluster)
            {
                if (l.GoneAt.ContainsKey(c) || AIDetonate.ExplosiveAt(server, tr, c, rt)) continue;
                l.GoneAt[c] = now; l.LastGone = now;
            }
            // 검수 반영 1: R4 waits on the R1-checked value only, and every cluster closes by its cap from first sight
            var end = AIDetonateRules.WatchEnd(l.Cluster.Count, l.GoneAt.Count, since, l.GoneAt.Count > 0 ? (float)(l.LastGone - l.FirstSeen) : 0f, l.TWait, l.TimerRunning, l.TimerRunning ? l.Left : 0f);
            bool capped = end == AIDetonateRules.End.Running && since >= AIDetonateRules.WatchCap(l.Ant, l.Hops, l.TWait);
            if (capped) end = AIDetonateRules.End.Quiet;
            if (end == AIDetonateRules.End.Running) continue;
            l.Open = false; l.ClosedAt = now;
            double first = double.MaxValue; foreach (var g in l.GoneAt.Values) if (g < first) first = g;
            _closed[l.L] = new Closed { EntIndex = l.EntIndex, EntVersion = l.EntVersion, At = now };
            AIPlayerSpikeMod.Log($"BLAST close ({l.L.x},{l.L.y}) result={(end == AIDetonateRules.End.AllGone ? "exploded" : capped ? "quiet-cap" : "quiet")} gone={l.GoneAt.Count}/{l.Cluster.Count} first-gone {(l.GoneAt.Count > 0 ? $"+{first - l.FirstSeen:F2}s" : "none")} from first-seen; left at first sight {l.LeftFirst:F2} ({(l.LeftRead ? "read" : "est")} last)");
        }
        // new lit walls
        foreach (var kv in litNow)
        {
            var c = kv.Key; var w = kv.Value;
            bool inOpen = false;
            foreach (var l in _lits) if (l.Open && l.Has(c)) { inOpen = true; break; }
            if (inOpen) continue;
            if (_closed.TryGetValue(c, out var cl) && !AIDetonateRules.Reopens(cl.EntIndex == w.e.Index && cl.EntVersion == w.e.Version, cl.SawZero)) continue;
            _closed.Remove(c);
            OpenLit(server, tr, c, w.e, w.left, w.running, w.ant, now, rt, _litLast.Contains(c) ? -1f : sinceLastRead);
        }
        _litLast = new HashSet<(int x, int y)>(litNow.Keys);
        // old marks and clusters
        var oldMarks = new List<(int x, int y)>();
        foreach (var kv in _closed) if (now - kv.Value.At > AIDetonateRules.ClosedMarkKeep || now < kv.Value.At) oldMarks.Add(kv.Key);
        foreach (var c in oldMarks) _closed.Remove(c);
        _lits.RemoveAll(l => !l.Open && (now - l.ClosedAt > RecentKeep || now < l.ClosedAt));
        var oldHit = new List<(int x, int y)>();
        foreach (var kv in _hitters) if (now - kv.Value.at > 10.0 || now < kv.Value.at) oldHit.Add(kv.Key);
        foreach (var c in oldHit) _hitters.Remove(c);
    }

    private static void OpenLit(World server, AITileReader tr, (int x, int y) c, Entity e, float left, bool running, float antEntity, double now, float rt, float litWithin)
    {
        var em = server.EntityManager;
        var l = new Lit { Id = ++_seq, L = c, EntIndex = e.Index, EntVersion = e.Version, FirstSeen = now, LeftAt = now, LitWithin = litWithin <= AIDetonateRules.FreshGap ? litWithin : -1f };
        // the kind: R from IsExplosiveCD -> ExplosionCD.radius (at least the measured 2.0), the anticipation
        float r = AIDetonateRules.DefaultRadius, ant = antEntity;
        if (tr.HasWall(new int2(c.x, c.y), out TileCD w, out _, out _) && AIWallData.TryGet(server, w.tileset, out _, out _, out ObjectID obj))
        {
            l.Kind = obj.ToString();
            if (!_kinds.TryGetValue((int)obj, out var k))
            {
                k = (AIDetonateRules.DefaultRadius, 0f);
                var prefab = AIGameData.PrimaryPrefab(em, obj, 0);
                if (prefab != Entity.Null && em.HasComponent<IsExplosiveCD>(prefab))
                {
                    var ix = em.GetComponentData<IsExplosiveCD>(prefab);
                    var xp = AIGameData.PrimaryPrefab(em, ix.explosionID, 0);
                    if (xp != Entity.Null && em.HasComponent<ExplosionCD>(xp)) k.r = Math.Max(em.GetComponentData<ExplosionCD>(xp).radius, AIDetonateRules.DefaultRadius);
                }
                if (prefab != Entity.Null && em.HasComponent<ExplodeStateCD>(prefab)) k.ant = em.GetComponentData<ExplodeStateCD>(prefab).anticipationDuration;
                _kinds[(int)obj] = k;
            }
            r = k.r; if (ant <= 0f) ant = k.ant;
        }
        if (ant <= 0f) ant = AIDetonateRules.DefaultAnticipation;
        l.R = r; l.Ant = ant; l.DSafe = AIDetonateRules.DSafe(r); l.TWait = AIDetonateRules.TWait(ant);
        l.Cluster = AIDetonateRules.Cluster(c, x => AIDetonate.ExplosiveAt(server, tr, x, rt), AIDetonateRules.RLink(r), AIDetonateRules.WatchScan, out l.Overflow, out l.Hops);
        if (l.Overflow) l.OverflowDir = AIDetonateRules.OverflowDir(c, l.Cluster, AIDetonateRules.WatchScan);
        l.Left = AIDetonateRules.BlastLeft(left >= 0f, running, left, ant, 0f, l.LitWithin, out l.LeftRead, out l.Skew); l.LeftFirst = l.Left; l.TimerRunning = l.LeftRead && l.Left > 0f;
        l.ExpectedEnd = now + AIDetonateRules.ExpectedAfter(AIDetonateRules.EndLeft(l.Left, ant, 0f), l.Hops);
        // who lit it: the one whose swing at that cell was noted, else the one body next to it (추정), else nobody known
        if (_hitters.TryGetValue(c, out var h) && now - h.at <= 3.0 && now >= h.at) { l.By = h.name; l.ByHow = "친 쪽"; l.BySure = true; }
        else WhoNear(server, c, l);
        _lits.Add(l);
        AIPlayerSpikeMod.Log($"BLAST lit ({c.x},{c.y}) kind={(l.Kind == "" ? "?" : l.Kind)} R={r:F1} ant={ant:F2} left={(left >= 0f && running ? left.ToString("F2") : "na")} est={AIDetonateRules.Estimate(ant, 0f):F2} used={(l.LeftRead ? "read" : l.Skew ? "est(skew)" : "est")} clock={_clock} lag={_lag:F2} fresh={(l.LitWithin >= 0f ? l.LitWithin.ToString("F2") : "na")} hops={l.Hops} cluster={l.Cluster.Count}{(l.Overflow ? "+" : "")} by={(l.By == "" ? "?" : l.By)}{(l.ByHow != "" ? "(" + l.ByHow + ")" : "")} t={now:F2}");
    }

    // 사용자 결정 2026-11-13 (원인 말하기): a body right next to the lit wall when it is first seen is taken as the one that
    // hit it — one AI character (its name), a person ("사람 플레이어"), or an enemy (its kind); none or several: not known
    private static void WhoNear(World server, (int x, int y) c, Lit l)
    {
        var em = server.EntityManager;
        string who = ""; int n = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                bool person = em.HasComponent<PlayerGhost>(e), enemy = em.HasComponent<EnemyCD>(e);
                if (!person && !enemy) continue;
                var p = em.GetComponentData<LocalTransform>(e).Position;
                if (AIDetonateRules.Dist(p.x, p.z, c) > 1.9f) continue;
                n++;
                var a = person ? AIPlayerSpikeMod.AiAgentOf(e) : null;
                who = a != null ? a.Name : person ? "사람 플레이어" : em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "적";
            }
        if (n == 1) { l.By = who; l.ByHow = "곁에 있던 쪽(추정)"; }
    }

    // 폭발 벽 2차 (원인 말하기): who lit the cluster a gone wall at c belonged to, for the down cause — "나" when it is
    // this AI, "" not known, null when the wall was in no cluster seen lit
    // 검수 반영 3: sure = the name is the AI whose own swing hit the wall (else only the one body next to it at first sight)
    public static string LitByFor((int x, int y) c, string me, out bool sure)
    {
        sure = false;
        for (int i = _lits.Count - 1; i >= 0; i--)
            if (_lits[i].Has(c)) { string by = _lits[i].By ?? ""; sure = _lits[i].BySure; return by == me ? "나" : by; }
        return null;
    }
    // ... the cluster an explosion at (x, z) came from (within 1.5 tiles of one of its walls)
    public static string LitByNear(float x, float z, string me, out bool sure)
    {
        sure = false;
        for (int i = _lits.Count - 1; i >= 0; i--)
            if (_lits[i].MinDist(x, z) <= 1.5f) { string by = _lits[i].By ?? ""; sure = _lits[i].BySure; return by == me ? "나" : by; }
        return null;
    }

    // Is (x, y) within the safe distance of an open lit cluster (skip: one whose cells are all in `except`)
    public static bool InsideAny(float x, float y, IList<(int x, int y)> except = null)
    {
        foreach (var l in _lits)
        {
            if (!l.Open) continue;
            if (except != null && except.Count > 0 && l.Cluster.TrueForAll(c => except.Contains(c))) continue;
            if (l.MinDist(x, y) < l.DSafe) return true;
        }
        return false;
    }
}

// The 1차 skill (2-2). Started only by the TEST-ONLY command.
public class DetonateSkill : AISkill
{
    private readonly int2 _e;
    private AIDetonate.Plan _plan;
    private enum Phase { Approach, Announce, Swing, Retreat }
    private Phase _phase;
    private float _phaseStart, _swingAt, _slotSince, _stuckSince, _lastMoveCheck;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private int _slot = -1; private AIHandLease _hand;
    private int _pathIdx; private bool _greedy; private (int x, int y) _greedyCell;
    private float3 _lastPos, _stuckAnchor; private int _tileHpFirst = -2; private bool _firstDamage; private float _moveStartAt = -1f;
    private AIDetonateRules.Fuse _fuse = AIDetonateRules.Fuse.Waiting;
    private float2 _face;

    public DetonateSkill(int2 e) { Name = "폭발벽터뜨리기"; _e = e; SetWorkKey($"detonate:{e.x},{e.y}", FailureWorkKeyFact.AtTile("detonate:#,#", e.x, e.y)); }
    // TEST ONLY (2차 X12, F1): '/ai <member> detonate x z failswing' — the skill fails right after its swing (as an
    // exception would), so the dodge takes the walk out over
    public bool FailAfterSwing;

    private Entity _player;

    public override bool Start(World server, Entity player, float now)
    {
        _player = player;
        // F2: one blast zone at a time (a second hit would overwrite the open zone's walls and times)
        if (AIDetonate.ZoneOpen) { Status = SkillStatus.Failed; Reason = "안 침: 앞 폭발 대기 중(폭발 구역이 아직 열려 있음)"; return false; }
        if (!AIDetonate.Judge(server, player, _e, now, null, out _plan, out string why))
        {
            Status = SkillStatus.Failed; Reason = "안 침: " + why; return false;
        }
        var st = _plan.Stand;
        _face = math.normalize(new float2(_e.x - st.x, _e.y - st.y));
        AIPlayerSpikeMod.Log($"DETONATE plan E=({_e.x},{_e.y}) cluster={_plan.Cluster.Count} [{Cells(_plan.Cluster)}] S=({st.x},{st.y}) Q path=[{Cells(_plan.Retreat)}] R={_plan.Radius:F1} T_run={AIDetonateRules.TRun:F1} T_wait={AIDetonateRules.TWait(0f):F1}");
        Facts.Add($"E=({_e.x},{_e.y}) wall={_plan.Wall} cluster={_plan.Cluster.Count} stand=({st.x},{st.y}) retreat={_plan.Retreat.Count} tiles");
        _walk.Start(server, player, new int2(st.x, st.y), 0.3f, now);
        _phase = Phase.Approach; _phaseStart = now;
        return true;
    }

    private static string Cells(List<(int x, int y)> l)
    {
        if (l == null) return "";
        var sb = new StringBuilder();
        foreach (var c in l) sb.Append(sb.Length > 0 ? " " : "").Append($"({c.x},{c.y})");
        return sb.ToString();
    }

    // the hand slot holds the tool the judge priced: its id and variation, not broken
    private bool HoldsPlanTool(World server, Entity player)
        => _slot >= 0 && AIInventory.Read(server, player, _slot, out var item) && item.objectID == _plan.Tool && item.variation == _plan.ToolVariation
            && !PlayerController.ItemIsBroken(item.objectData);

    public override BodyInput Tick(World server, Entity player, float now)
    {
        float3 pos = AIBody.Pos(server, player);
        switch (_phase)
        {
            case Phase.Approach:
            {
                var stn = _walk.Step(server, player, now, out var walkIn, holdSlot: 0);
                if (stn == WalkStatus.Failed) return FinishWalkFail(_walk, "치는 자리로 못 감: ");
                if (stn != WalkStatus.Arrived) return walkIn;
                _walk.Stop();
                // the second look at the stand (people's approach now has a history)
                if (!AIDetonate.Judge(server, player, _e, now, _plan, out _plan, out string why)) return Finish(SkillStatus.Failed, "취소: " + why);
                _slot = AIBody.HandSlot(server, player, true, out string what, out string swap, wall: true, wallReduction: _plan.WallRed);
                if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
                // the judge may price another tool than the hand rule's best (the best did not light this wall): that one to the hotbar
                if (!HoldsPlanTool(server, player)) { int planSlot = AIItems.ToHotbar(server, player, _plan.Tool, _plan.ToolVariation, out string moved); if (planSlot >= 0) { _slot = planSlot; if (moved != "") Facts.Add(moved); } }
                if (!HoldsPlanTool(server, player))
                    return Finish(SkillStatus.Failed, $"취소: {_plan.Tool}을(를) 손 칸에 둘 수 없음(쥘 도구 {what})");
                _hand = new AIHandLease(server, player, _slot, true);
                _slotSince = AIBody.HeldSlot == _slot ? now - 1f : now;
                var st = _plan.Stand;
                AIPlayerSpikeMod.Reply($"({_e.x},{_e.y}) 폭발 벽 터뜨릴게, 3초 뒤 {AIDetonateRules.DSafe(_plan.Radius):F0}칸 안 위험 — 가까이 오지 마", ChatKind.Say);
                AIPlayerSpikeMod.Log($"DETONATE announce at S=({st.x},{st.y})");
                _phase = Phase.Announce; _phaseStart = now;
                return new BodyInput { face = _face, slot = _slot };
            }
            case Phase.Announce:
            {
                string handChanged = _hand.Check(server, player, out bool handReady);
                if (handChanged != null) return Finish(SkillStatus.Failed, "취소: " + handChanged);
                if (now - _phaseStart > 5f) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("취소: 알림 뒤 5초 안에 손 칸이 준비되지 않음", "취소: 알림 뒤 #초 안에 손 칸이 준비되지 않음"));   // 좋을 것 8 (before the lock)
                // one second after the warning (the approach of people is measured over it) and the tool held for 0.6 s
                if (now - _phaseStart < 1.0f || !handReady || now - _slotSince < 0.6f) return new BodyInput { face = _face, slot = _slot };
                if (!AIDetonate.Judge(server, player, _e, now, _plan, out _plan, out string why)) return Finish(SkillStatus.Failed, "취소(알림 뒤): " + why);
                // the last look may price another tool (one picked up meanwhile): the hand must hold that one, else no swing
                if (!HoldsPlanTool(server, player)) return Finish(SkillStatus.Failed, $"취소(알림 뒤): 손 칸의 도구가 판정한 {_plan.Tool}(변형 {_plan.ToolVariation})이 아님");
                // M1·M3: from this input on the fuse counts as lit — whatever happens, the body backs off
                AIDetonate.Lock(Run, now);
                AIDetonate.OpenZone(server, player, _plan.Cluster, _e, _plan.Wall, AIDetonateRules.DSafe(_plan.Radius), AIDetonateRules.TWait(0f), now);
                _tileHpFirst = AIWallData.TileEntityHealth(server, _e);
                _swingAt = now; _phase = Phase.Swing; _phaseStart = now;
                AIPlayerSpikeMod.Log($"DETONATE swing t={now:F2} tileHp={_tileHpFirst}");
                AIBlastWatch.NoteHitter((_e.x, _e.y), AIAgent.Cur.Name, server);   // 2차: the lit wall is this AI's
                return new BodyInput { face = _face, slot = _slot, primary = true };
            }
            case Phase.Swing:
            {
                WatchFuse(server, now);
                if (now - _swingAt < 0.3f) return new BodyInput { face = _face, slot = _slot, primary = true };
                if (!_firstDamage) AIPlayerSpikeMod.Log("DETONATE first-damage not-seen yet (backing off)");
                if (FailAfterSwing) { AIPlayerSpikeMod.Log("DETONATE failswing (TEST ONLY): failing after the swing"); return Finish(SkillStatus.Failed, "시험용 failswing: 휘두른 뒤 실패로 끝냄"); }
                _phase = Phase.Retreat; _phaseStart = now; _pathIdx = 0; _greedy = false; _lastPos = pos; _stuckSince = now; _stuckAnchor = pos; _lastMoveCheck = now;
                AIDetonate.SetRetreatWalking(Run);
                AIPlayerSpikeMod.Log($"DETONATE retreat start t=+{now - _swingAt:F2}s");
                return Walk(server, player, now, pos);
            }
            default:
                WatchFuse(server, now);
                return Walk(server, player, now, pos);
        }
    }

    // The first damage on E after the swing (M3), kept in _fuse: Lit once seen, Unlit when none came within
    // AIDetonateRules.FirstDamageWait of the swing (this tool — id and variation — on this wall is then remembered for the run,
    // so the judge does not pick it again: AIDetonateRules.ToolWhy), else Waiting.
    private void WatchFuse(World server, float now)
    {
        if (_fuse != AIDetonateRules.Fuse.Waiting) return;
        int hp = AIWallData.TileEntityHealth(server, _e);
        _fuse = AIDetonateRules.FuseState(_tileHpFirst, hp, _plan.WallMaxHp, now - _swingAt);
        if (_fuse == AIDetonateRules.Fuse.Lit) { _firstDamage = true; AIDetonate.NoteFirstDamage(true); AIPlayerSpikeMod.Log($"DETONATE first-damage seen +{now - _swingAt:F2}s tileHp {_tileHpFirst}->{hp}"); }
        else if (_fuse == AIDetonateRules.Fuse.Unlit)
        {
            AIDetonateRules.NoteUnlit(_plan.Tool.ToString(), _plan.ToolVariation, _plan.Wall);
            AIPlayerSpikeMod.Log($"DETONATE first-damage not-seen +{now - _swingAt:F2}s tileHp {_tileHpFirst}->{hp}: unlit — {_plan.Tool} variation {_plan.ToolVariation} on {_plan.Wall} not picked again in this run");
        }
    }

    // Not lit, standing at the safe distance: the zone closes, the skill fails, then the lock goes.
    private BodyInput EndUnlit(World server, Entity player, float now)
    {
        AIDetonate.SetRetreatWalking(0);
        AIDetonate.CloseUnlit(now);
        var done = Finish(SkillStatus.Failed, "불 안 붙음: " + AIDetonateRules.UnlitText(_plan.Tool.ToString(), _plan.ToolVariation, _plan.Wall));
        AIDetonate.Unlock(server, player, now, "unlit");
        return done;
    }

    // The own walk out (M2·R3): along the planned cells; done as soon as the body stands dSafe from every cluster wall.
    private BodyInput Walk(World server, Entity player, float now, float3 pos)
    {
        float dSafe = AIDetonateRules.DSafe(_plan.Radius);
        float minD = AIDetonateRules.MinDist(pos.x, pos.z, _plan.Cluster);
        if (_moveStartAt < 0f && math.distance(pos.xz, _lastPos.xz) > 0.05f) { _moveStartAt = now; AIPlayerSpikeMod.Log($"DETONATE move-start +{now - _swingAt:F2}s"); }
        // 2차 2-1: another cluster lit while walking out: out of its safe distance too
        bool otherLit = !AITestSwitches.DodgeOff && AIBlastWatch.InsideAny(pos.x, pos.z, _plan.Cluster);
        if (minD >= dSafe && !otherLit)
        {
            // at the safe distance before the fuse is known: stand until it is (FirstDamageWait after the swing)
            if (_fuse == AIDetonateRules.Fuse.Waiting) return new BodyInput { slot = _slot };
            if (_fuse == AIDetonateRules.Fuse.Unlit) return EndUnlit(server, player, now);
            string note = $"물러남 +{now - _swingAt:F2}s, 무리에서 {minD:F2}칸{(_greedy ? "(막혀서 한 칸씩)" : "")}";
            AIPlayerSpikeMod.Log($"DETONATE retreat done t=+{now - _swingAt:F2}s dist={minD:F2} greedy={_greedy}");
            AIDetonate.NoteRetreat(note);
            AIDetonate.SetRetreatWalking(0);
            // F1: the skill ends first, then the lock goes: a deferred stop applied now finds no running skill
            var done = Finish(SkillStatus.Done, note + " — 폭발 대기는 구역이 맡음");
            AIDetonate.Unlock(server, player, now, "arrived");
            return done;
        }
        // a teleport (R3): the planned way is dropped; from where the body is now, step by step away
        if (math.distance(pos.xz, _lastPos.xz) > 1.5f && !_greedy) { _greedy = true; AIPlayerSpikeMod.Log($"DETONATE tp-moved to ({pos.x:F2},{pos.z:F2}); the way is dropped"); }
        // stuck for 0.3 s (an enemy or object on the way): the greedy step
        // 좋을 것 6: stuck = under 0.1 tile moved over a 0.3 s window (not per frame: a high frame rate is no stop)
        if (math.distance(pos.xz, _stuckAnchor.xz) > 0.1f) { _stuckSince = now; _stuckAnchor = pos; }
        else if (!_greedy && now - _stuckSince > 0.3f) { _greedy = true; AIPlayerSpikeMod.Log("DETONATE retreat greedy (stuck 0.3 s)"); }
        _lastPos = pos;
        var tr = new AITileReader(server);
        float2 target;
        if (!_greedy && _plan.Retreat != null && _pathIdx < _plan.Retreat.Count)
        {
            var c = _plan.Retreat[_pathIdx];
            if (math.distance(pos.xz, new float2(c.x, c.y)) < 0.35f && _pathIdx < _plan.Retreat.Count - 1) { _pathIdx++; c = _plan.Retreat[_pathIdx]; }
            target = new float2(c.x, c.y);
        }
        else
        {
            var here = AIBody.TileOf(pos);
            HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
            // 2차 2-1: away from the own cluster and every other lit one (each with its safe distance)
            var groups = AITestSwitches.DodgeOff ? new List<AIDetonateRules.Group>() : AIDetonate.WatchGroups(null);
            groups.RemoveAll(g => ((List<(int x, int y)>)g.Cells).TrueForAll(c => _plan.Cluster.Contains(c)));
            groups.Add(new AIDetonateRules.Group { Cells = _plan.Cluster, DSafe = dSafe });
            if (AIDetonateRules.GreedyDodge((here.x, here.y), c => AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, null), groups, out var next)) target = new float2(next.x, next.y);
            else
            {
                // no better cell: straight away from the nearest wall
                (int x, int y) nw = _plan.Cluster[0]; float bd = float.MaxValue;
                foreach (var w in _plan.Cluster) { float d = AIDetonateRules.Dist(pos.x, pos.z, w); if (d < bd) { bd = d; nw = w; } }
                var away = pos.xz - new float2(nw.x, nw.y);
                target = pos.xz + (math.lengthsq(away) > 1e-4f ? math.normalize(away) : new float2(1f, 0f));
            }
        }
        return new BodyInput { move = AIBody.DirTo(pos, target), slot = _slot };
    }

    public override void Cleanup(World server)
    {
        try { _walk.Stop(); } catch { }
        AIDetonate.SetRetreatWalking(0);
        // ended any other way while locked (down, exception): the lock goes; the zone keeps watching
        if (AIDetonate.Locked && Status != SkillStatus.Running)
        {
            try { AIDetonate.Unlock(server, _player, Time.realtimeSinceStartup, "skill ended: " + Reason); } catch (Exception e) { AIPlayerSpikeMod.LogError("detonate: unlock on cleanup failed", e); }
        }
    }
}

// D0 probe (1-1): one swing (swing1 / side: 0.3 s of the button) or one input frame (tap) at the given wall, then done;
// the DETPROBE lines go on for 10 s (AIDetonate.Frame). The scene moves the body away with /ai tp.
public class DetProbeSkill : AISkill
{
    private readonly int2 _t; private readonly string _mode;
    private int _slot = -1; private AIHandLease _hand; private float _slotSince, _swingAt = -1f; private float2 _face;
    private int _frames;

    public DetProbeSkill(int2 t, string mode) { Name = "폭발벽탐침"; _t = t; _mode = mode; SetWorkKey($"detprobe:{t.x},{t.y}", FailureWorkKeyFact.AtTile("detprobe:#,#", t.x, t.y)); }

    public override bool Start(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        tr.Read(_t, out var cell);
        if (cell.HasWall && cell.HasImmune) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason)); return false; }
        if (!cell.HasWall || !AIWallData.TryGet(server, cell.Wall.tileset, out _, out int red, out int maxPerHit, out int minPerHit, out _)) { Status = SkillStatus.Failed; Reason = "벽 자료 못 읽음"; return false; }
        if (!AIBody.BestMiningFor(server, player, red, out int bestSlot, out ObjectID id, out int b)) { Status = SkillStatus.Failed; Reason = "가진 캐는 도구가 없음"; return false; }
        int variation = AIInventory.Read(server, player, bestSlot, out var best) ? best.variation : 0;
        _slot = AIBody.HandSlot(server, player, true, out _, out string swap, wall: true, wallReduction: red);
        if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
        // the bonus and damage below are this item's (id and variation): the hand must hold it
        if (_slot < 0 || !AIInventory.Read(server, player, _slot, out var inHand) || inHand.objectID != id || inHand.variation != variation || PlayerController.ItemIsBroken(inHand.objectData))
        { Status = SkillStatus.Failed; Reason = $"{id}(변형 {variation})을(를) 손 칸에 둘 수 없음"; return false; }
        int lasting = AIBasePlan.LastingMining(server, player);
        int gross = AIHandCapabilities.Gross(AIMiningData.Bare, b, lasting), est = gross - red;
        _hand = new AIHandLease(server, player, _slot, true);
        _slotSince = AIBody.HeldSlot == _slot ? now - 1f : now;
        var pos = AIBody.Pos(server, player);
        var d = new float2(_t.x, _t.y) - pos.xz;
        _face = math.lengthsq(d) > 1e-4f ? math.normalize(d) : new float2(0f, -1f);
        AIDetonate.StartProbe(server, player, _t, _mode, now, id, variation, b, red, lasting, est, maxPerHit, AIHandCapabilities.NetHit(gross, red, maxPerHit, minPerHit));
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_swingAt < 0f)
        {
            string ch = _hand.Check(server, player, out bool ready);
            if (ch != null) return Finish(SkillStatus.Failed, ch);
            if (!ready || now - _slotSince < 0.6f) return new BodyInput { face = _face, slot = _slot };
            var trTick = new AITileReader(server);
            trTick.Read(_t, out var tickCell);
            if (tickCell.HasWall && tickCell.HasImmune)
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason));
            _swingAt = now; AIDetonate.NoteProbeSwing(now);
            AIBlastWatch.NoteHitter((_t.x, _t.y), AIAgent.Cur.Name, server);   // 2차: the lit wall is this AI's
            return new BodyInput { face = _face, slot = _slot, primary = true };
        }
        _frames++;
        bool hold = _mode == "tap" ? _frames < 1 : now - _swingAt < 0.3f;
        if (hold) return new BodyInput { face = _face, slot = _slot, primary = true };
        return Finish(SkillStatus.Done, $"탐침 {_mode}: 입력 끝 (+{now - _swingAt:F2}s), 기록은 10초 동안 이어짐");
    }
}

// 폭발 벽 2차 C3 (detonate2-design 2-3 ~ 2-6): back off every lit cluster whose safe distance the body is in. Started by
// AIDetonate.DodgeFrame only (never by a choice). From Start the lock holds (1차 2-3: no new skill, stops wait and are
// dropped at the end, no brain). Ends at the first of: standing D_safe from every lit cluster (Done), the clusters
// dodged all closed (Done), the breakdown guard (Failed) — the skill first, then the lock (F1).
public class DodgeSkill : AISkill
{
    private readonly List<int> _ids;
    private readonly string _cut;
    private (int x, int y) _first;
    private float _start, _limitAt, _stuckSince, _moveStartAt = -1f, _leftAtStart = -1f, _exitPad;
    private double _serverStart;
    private List<(int x, int y)> _path; private int _pathIdx; private bool _greedy, _noWayLogged;
    private float3 _lastPos, _stuckAnchor, _startPos;
    private Entity _player;

    public DodgeSkill(List<int> ids, (int x, int y) first, string cut)
    {
        Name = "폭발피하기"; _ids = new List<int>(ids); _first = first; _cut = cut ?? "";
        SetWorkKey($"dodge:{first.x},{first.y}", FailureWorkKeyFact.AtTile("dodge:#,#", first.x, first.y));
    }

    private List<AIBlastWatch.Lit> Lits()
    {
        var l = new List<AIBlastWatch.Lit>();
        foreach (var lit in AIBlastWatch.Open) if (_ids.Contains(lit.Id)) l.Add(lit);
        return l;
    }

    private static List<AIDetonateRules.Group> Groups(List<AIBlastWatch.Lit> lits, float pad = 0f)
        => lits.ConvertAll(l => new AIDetonateRules.Group { Cells = l.Cluster, DSafe = l.DSafe + pad });

    // F2·R3: the guard = the latest expected end of the clusters dodged − the start + 0.5 (at least 2.0), counted again
    // whenever a cluster joins
    private void SetLimit(List<AIBlastWatch.Lit> lits)
    {
        double latest = _serverStart;
        foreach (var l in lits) if (l.ExpectedEnd > latest) latest = l.ExpectedEnd;
        float lim = AIDetonateRules.DodgeLimit((float)(latest - _serverStart));
        _limitAt = _start + lim;
        AIDetonate.SetLockGuard(lim);
    }

    public override bool Start(World server, Entity player, float now)
    {
        _player = player; _start = now; _serverStart = AIBlastWatch.Now(server);
        var lits = Lits();
        if (lits.Count == 0) { Status = SkillStatus.Failed; Reason = "피할 불붙은 무리가 이미 닫힘"; return false; }
        AIDetonate.Lock(Run, now, "dodge", AIDetonateRules.DodgeLimitMin);
        AIDetonate.NoteDodged(_ids);
        SetLimit(lits);
        var pos = AIBody.Pos(server, player); _startPos = pos; _lastPos = pos; _stuckAnchor = pos; _stuckSince = now;
        float need = -AIDetonateRules.GroupMargin(pos.x, pos.z, Groups(lits));
        Plan(server, player, pos, lits, out float budget);
        var l0 = lits[0];
        AIPlayerSpikeMod.Log($"DODGE start @{AIAgent.Cur.Name} lit=({l0.L.x},{l0.L.y}) clusters={lits.Count} dist={l0.MinDist(pos.x, pos.z):F2} need={need:F2} left={_leftAtStart:F2} budget={budget:F1}칸 path={(_path == null ? "none" : _path.Count.ToString())} limit={_limitAt - now:F2}s cut='{_cut}'");
        Facts.Add($"lit=({l0.L.x},{l0.L.y}) cluster={l0.Cluster.Count} left={_leftAtStart:F2}s by={(l0.By == "" ? "?" : l0.By)}");
        return true;
    }

    // the way out from here: the budget from the smallest time left of the clusters the body is in (G7)
    private void Plan(World server, Entity player, float3 pos, List<AIBlastWatch.Lit> lits, out float budget)
    {
        double sn = AIBlastWatch.Now(server);
        float left = float.MaxValue;
        foreach (var l in lits) if (l.MinDist(pos.x, pos.z) < l.DSafe) left = Math.Min(left, l.LeftNow(sn));
        if (left == float.MaxValue) left = 0f;
        if (_leftAtStart < 0f) _leftAtStart = left;
        budget = AIDetonateRules.DodgeBudget(left);
        var tr = new AITileReader(server);
        var here = AIBody.TileOf(pos);
        HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
        var shut = AIEdge.ShutDoorsNear(server, here, 30);
        Func<(int x, int y), bool> walkable = c => AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, shut);
        // D8: never into an unlit explosive cluster's linked reach
        var lit = new HashSet<(int x, int y)>(); foreach (var l in AIBlastWatch.Open) foreach (var c in l.Cluster) lit.Add(c);
        var others = new List<(int x, int y)>();
        float rt = Time.realtimeSinceStartup; int sc = AIDetonateRules.ScanRadius;
        for (int dx = -sc; dx <= sc; dx++) for (int dy = -sc; dy <= sc; dy++) { var c = (here.x + dx, here.y + dy); if (!lit.Contains(c) && AIDetonate.ExplosiveAt(server, tr, c, rt)) others.Add(c); }
        float rl = AIDetonateRules.RLink(AIDetonateRules.DefaultRadius);
        // 2-4 (검수 반영 4): never toward the side an overflowing cluster goes on past the read square
        var ov = new List<(float x, float y)>(); foreach (var l in lits) if (l.Overflow && (l.OverflowDir.x != 0f || l.OverflowDir.y != 0f)) ov.Add(l.OverflowDir);
        var here0 = (here.x, here.y);
        Func<(int x, int y), bool> avoid = c => others.Count > 0 && AIDetonateRules.MinDist(c.x, c.y, others) < rl || ov.Exists(d => AIDetonateRules.TowardOverflow(here0, c, d));
        if (ov.Count > 0) AIPlayerSpikeMod.Log($"DODGE overflow: away from {ov.Count} cluster(s) going on past the read square");
        var baseGroups = Groups(lits);
        _exitPad = 0f;
        _path = null;
        if (budget > 0f)
        {
            var padded = AIDetonateRules.PickDodge((here.x, here.y), walkable, Groups(lits, AIDetonateRules.DodgeExitPad), budget, avoid);
            if (padded != null && (padded.Count > 0 || AIDetonateRules.GroupMargin(pos.x, pos.z, baseGroups) >= AIDetonateRules.DodgeExitPad))
            {
                _path = padded;
                _exitPad = AIDetonateRules.DodgeExitPad;
            }
            else
            {
                _path = AIDetonateRules.PickDodge((here.x, here.y), walkable, baseGroups, budget, avoid);
            }
        }
        _pathIdx = 0;
        if (_path == null)
        {
            float need = -AIDetonateRules.GroupMargin(pos.x, pos.z, baseGroups);
            AIPlayerSpikeMod.Log(budget <= 0f ? $"DODGE cannot-clear need={need:F2} have={budget:F1}칸 (left {left:F2}s)" : $"DODGE greedy (no way out within {budget:F1} tiles)");
            int far = AIDetonateRules.FarSteps(left);
            _path = AIDetonateRules.PickDodgeFarthest((here.x, here.y), walkable, baseGroups, far, avoid);
            if (_path != null && _path.Count > 0)
            {
                var end = _path[_path.Count - 1];
                AIPlayerSpikeMod.Log($"DODGE farthest to ({end.x},{end.y}) in {_path.Count} steps (of {far}), margin {AIDetonateRules.GroupMargin(here.x, here.y, baseGroups):F2} -> {AIDetonateRules.GroupMargin(end.x, end.y, baseGroups):F2}");
                _greedy = false;
            }
            else { _path = null; _greedy = true; }
        }
        else _greedy = false;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var pos = AIBody.Pos(server, player);
        // R3: a cluster lit since, whose reach the body is in, joins (the guard counted again)
        bool joined = false;
        foreach (var l in AIBlastWatch.Open)
            if (!_ids.Contains(l.Id) && l.MinDist(pos.x, pos.z) < l.DSafe) { _ids.Add(l.Id); joined = true; AIPlayerSpikeMod.Log($"DODGE add lit=({l.L.x},{l.L.y}) (another cluster lit while backing off)"); }
        if (joined) AIDetonate.NoteDodged(_ids);
        var lits = Lits();
        if (joined && lits.Count > 0) SetLimit(lits);
        if (_moveStartAt < 0f && math.distance(pos.xz, _startPos.xz) > 0.05f) { _moveStartAt = now; AIPlayerSpikeMod.Log($"DODGE move-start +{now - _start:F2}s"); }
        if (lits.Count == 0) return End(server, player, now, pos, SkillStatus.Done, "무리 끝남", "cluster-closed");
        var groups = Groups(lits);
        float margin = AIDetonateRules.GroupMargin(pos.x, pos.z, groups);
        if (margin >= _exitPad) return End(server, player, now, pos, SkillStatus.Done, "도착", "dodge-arrived");
        if (now >= _limitAt) return End(server, player, now, pos, SkillStatus.Failed, "고장 막이", "failsafe");
        // a teleport drops the way; stuck for 0.3 s (under 0.1 tile): the greedy step
        if (math.distance(pos.xz, _lastPos.xz) > 1.5f && !_greedy) { _greedy = true; AIPlayerSpikeMod.Log($"DODGE tp-moved to ({pos.x:F2},{pos.z:F2}); the way is dropped"); }
        if (math.distance(pos.xz, _stuckAnchor.xz) > 0.1f) { _stuckSince = now; _stuckAnchor = pos; }
        else if (!_greedy && now - _stuckSince > 0.3f) { _greedy = true; AIPlayerSpikeMod.Log("DODGE greedy (stuck 0.3 s)"); }
        if (_exitPad > 0f && margin >= 0f && (_greedy || _path == null || _path.Count == 0))
            return End(server, player, now, pos, SkillStatus.Done, "도착", "dodge-arrived");
        _lastPos = pos;
        float2 target;
        if (!_greedy && _path != null && _path.Count > 0)
        {
            var c = _path[_pathIdx];
            if (math.distance(pos.xz, new float2(c.x, c.y)) < 0.35f)
            {
                if (_pathIdx < _path.Count - 1) { _pathIdx++; c = _path[_pathIdx]; }
                else
                {
                    if (_exitPad > 0f && margin >= 0f) return End(server, player, now, pos, SkillStatus.Done, "도착", "dodge-arrived");
                    Plan(server, player, pos, lits, out _); return new BodyInput();
                }
            }
            target = new float2(c.x, c.y);
        }
        else
        {
            var tr = new AITileReader(server);
            var here = AIBody.TileOf(pos);
            HashSet<int2> blocked; try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
            if (AIDetonateRules.GreedyDodge((here.x, here.y), c => AIEdge.StandOk(tr, new int2(c.x, c.y), blocked, null), groups, out var next)) target = new float2(next.x, next.y);
            else
            {
                // 2-6: no better cell: straight away from the nearest lit wall
                if (!_noWayLogged) { _noWayLogged = true; AIPlayerSpikeMod.Log("DODGE no-way (no better cell; pushing straight away from the nearest lit wall)"); }
                (int x, int y) nw = lits[0].Cluster[0]; float bd = float.MaxValue;
                foreach (var l in lits) foreach (var w in l.Cluster) { float d = AIDetonateRules.Dist(pos.x, pos.z, w); if (d < bd) { bd = d; nw = w; } }
                var away = pos.xz - new float2(nw.x, nw.y);
                target = pos.xz + (math.lengthsq(away) > 1e-4f ? math.normalize(away) : new float2(1f, 0f));
            }
        }
        return new BodyInput { move = AIBody.DirTo(pos, target) };
    }

    // F1: the skill ends first, then the lock goes (the stops deferred under it are dropped: AIDetonate.Unlock)
    private BodyInput End(World server, Entity player, float now, float3 pos, SkillStatus st, string how, string why)
    {
        float dist = float.MaxValue; foreach (var l in AIBlastWatch.Open) if (_ids.Contains(l.Id)) dist = Math.Min(dist, l.MinDist(pos.x, pos.z));
        float walked = math.distance(pos.xz, _startPos.xz);
        AIPlayerSpikeMod.Log($"DODGE done {how} dist={(dist == float.MaxValue ? "-" : dist.ToString("F2"))} walked={walked:F1} +{now - _start:F2}s{(_greedy ? " greedy" : "")}");
        string text = $"{(st == SkillStatus.Failed ? how + ": " : "")}({_first.x},{_first.y}) 폭발 벽 전조(무리 {_ids.Count}, 남은 약 {_leftAtStart:F1}초) — 물러남 {walked:F1}칸{(how == "무리 끝남" ? "(무리가 끝나 그침)" : "")}, 끊은 기술 '{(_cut == "" ? "없음" : _cut)}'";
        string shape = $"{(st == SkillStatus.Failed ? how + ": " : "")}(#,#) 폭발 벽 전조(무리 #, 남은 약 #초) — 물러남 #칸{(how == "무리 끝남" ? "(무리가 끝나 그침)" : "")}, 끊은 기술 '{(_cut == "" ? "없음" : _cut)}'";
        if (st == SkillStatus.Failed) PrepareFailure(shape, $"({_first.x},{_first.y})");
        var res = Finish(st, text);
        AIDetonate.Unlock(server, player, now, why);
        return res;
    }

    public override void Cleanup(World server)
    {
        // ended any other way (down, exception): the dodge's lock goes with it
        if (AIDetonate.LockedBy(Run) && Status != SkillStatus.Running)
        {
            try { AIDetonate.Unlock(server, _player, Time.realtimeSinceStartup, "skill ended: " + Reason); } catch (Exception e) { AIPlayerSpikeMod.LogError("dodge: unlock on cleanup failed", e); }
        }
    }
}
