// AIRangeProbe — 원거리 R0 측정 탐침 (TEST ONLY, 2026-11-23; 전투 전종 설계 6절 단계 7 R0, design-2c.md 13절 M3·M4·M6).
// It drives a HELD member's body (/ai <m> hold on: no model calls, no automatic actions, no combat mode) so that the game
// can be measured with nothing else deciding: AIBody.HeldTick asks Active/Tick every frame and sends what Tick returns.
// Nothing runs unless the host types the command (/ai is a test command: AIPlayers/testcmds.on), and it stops with
// "/ai <m> rprobe stop", at its own time limit, or when testcmds.on goes away. Product behaviour is not changed.
//   /ai <m> rprobe walk [secs=40] [aim=fwd|back|side] [press=hold|one] [leg=1.6] [axis=x|z]
//        M3: 3 s standing with the primary held (the shot interval standing, press → first projectile), then legs of
//        `leg` seconds along ±axis: walk, walk, shoot, shoot (the shoot legs walk too, with the primary held — or, press=one,
//        pressed once from 0.35 s into the leg until the projectile is seen). Lines: RPROBE leg (speed of the window after
//        0.3 s, the shot's slow-down), RPROBE shotseen / shotend (every own projectile), RPROBE walk end (kBow, shotLen, …).
//   /ai <m> rprobe foe [secs=30] [lead=0|1]
//        M4: stand; the nearest live enemy (25 tiles) is aimed at (lead=1: its position + its velocity × flight time, at
//        most 1.5 tiles) and shot whenever the ranged cooldown is over. Lines: RPROBE press (distance, the enemy's phase and
//        speed), RPROBE chase (every 0.2 s: the enemy's approach speed and phase), RPROBE shotend (hit = the projectile's
//        lastHitEnemy is the target), RPROBE foe end (distance bands, chase medians per phase).
//   /ai <m> rprobe swap [reps=5] [delays=pre,0,0.1,0.3,0.6]
//        M6: the ranged slot and the melee slot of the hotbar. One trial: the bow shoots (pre: the hand changes 0.05 s into
//        the press, before the projectile), then after the delay the hand goes to the melee slot with the primary held;
//        then back to the bow with the primary held. Lines: RPROBE swap / swapback (heldAfter, swingAfter / shotAfter, the
//        cooldowns then). No enemy needed.
//   /ai <m> rprobe move     one line: the walk speed effect (ConditionEffect.MovementSpeed), PlayerMovementCD.movementSpeed, the running conditions
//   /ai <m> rprobe mana     one line: the member's ManaCD (mana, maxMana, regen timers) and the held item
//   /ai <m> rprobe stop
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIRangeProbe
{
    private sealed class Shot
    {
        public Entity E; public int N; public ObjectID Id; public float SeenAt; public uint Tick0, TickLast; public float2 First, Last, Me;
        public readonly List<float> V = new List<float>(); public string Hit = "none"; public bool HitTarget; public Entity Target = Entity.Null;
        public int TargetHp0 = -1; public float DAtSeen = -1f; public int SeenFrame; public float EndAt = -1f; public string EndHow = "";
    }

    private sealed class St
    {
        public string Mode = ""; public float Start, Until; public Entity Player = Entity.Null;
        public readonly Dictionary<Entity, Shot> Live = new Dictionary<Entity, Shot>();
        public readonly List<Shot> Ending = new List<Shot>();
        public readonly HashSet<Entity> Old = new HashSet<Entity>();   // projectiles there before the start (not ours to count)
        public int Shots; public float LastShotAt = -1f; public bool LastShotWhileHeld;
        public readonly List<float> Intervals = new List<float>(), ProjV = new List<float>(), PressToShot = new List<float>();
        public int RSlot = -1, MSlot = -1; public string RName = "", MName = ""; public int Dur0 = -1, Mana0 = -1;
        public readonly List<(float t, float2 p)> Trail = new List<(float, float2)>();
        public float Speed; public bool HoldingPrimary; public float PressStart = -1f; public bool PressCounted;
        // walk
        public string Aim = "fwd", Press = "hold"; public float Leg = 1.6f; public float2 Axis = new float2(1f, 0f);
        public int LegN = -1; public float LegStart; public bool LegShoot; public float2 LegDir;
        public readonly List<(float t, float v)> LegV = new List<(float, float)>();
        public float2 LegP0, LegP1; public float LegT0 = -1f, LegT1; public uint LegTick0, LegTick1; public float Rate = 20f; public readonly List<float> WalkMean = new List<float>();
        public int LegShots0; public float LegPressAt = -1f, LegShotAt = -1f;
        public readonly List<float> WalkV = new List<float>(), ShootV = new List<float>(), SlowSecs = new List<float>(), SlowFrom = new List<float>(), VMinRatio = new List<float>();
        // foe
        public bool Lead; public Entity Target = Entity.Null; public float2 FoePos, FoeVel; public float FoeD = -1f; public float SampleAt = -99f; public float2 SamplePos; public float SampleD = -1f;
        public string FoePhase = "-"; public float FoeRadialV = float.NaN, FoeGroundV = float.NaN;
        public readonly Dictionary<string, List<float>> ChaseRadial = new Dictionary<string, List<float>>(), ChaseGround = new Dictionary<string, List<float>>();
        public readonly int[] BandShots = new int[7], BandHits = new int[7];
        public int FoeShots, FoeHits, FoeOther, FoeMiss;
        // swap
        public List<string> Delays = new List<string>(); public int Reps = 5, Trial, Stage; public float StageAt; public float ShotAt = -1f, SetAt = -1f, HeldAt = -1f, SwingAt = -1f;
        public uint MeleeStart0; public int ShotsAtSet; public bool ShotAfterSet; public string SetNote = "";
        public readonly Dictionary<string, List<float>> HeldAfter = new Dictionary<string, List<float>>(), SwingAfter = new Dictionary<string, List<float>>();
        public readonly Dictionary<string, int> Blocked = new Dictionary<string, int>();
        public readonly List<float> BackHeld = new List<float>(), BackShot = new List<float>();
    }

    private static readonly Dictionary<string, St> _st = new Dictionary<string, St>();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string F(float v, string f = "F2") => float.IsNaN(v) ? "-" : v.ToString(f, Inv);
    private static void Log(string s) => AIPlayerSpikeMod.Log("RPROBE " + s);

    public static bool Active
    {
        get
        {
            if (!AITestSwitches.Test) { if (_st.Count > 0) _st.Clear(); return false; }
            return _st.TryGetValue(AIAgent.Cur.Id ?? "", out var s) && s.Mode != "";
        }
    }

    // ------------------------------------------------------------------ the command
    public static void Command(World server, Entity player, string[] parts)
    {
        float now = Time.realtimeSinceStartup;
        string id = AIAgent.Cur.Id ?? "";
        string mode = parts.Length > 2 ? parts[2].ToLowerInvariant() : "";
        var kv = new Dictionary<string, string>(); var pos = new List<string>();
        for (int i = 3; i < parts.Length; i++) { int eq = parts[i].IndexOf('='); if (eq > 0) kv[parts[i].Substring(0, eq).ToLowerInvariant()] = parts[i].Substring(eq + 1); else pos.Add(parts[i]); }
        float Num(string key, int at, float def) { string v = kv.TryGetValue(key, out var x) ? x : at < pos.Count ? pos[at] : null; return v != null && float.TryParse(v, NumberStyles.Float, Inv, out float f) ? f : def; }
        if (mode == "stop") { if (_st.TryGetValue(id, out var o) && o.Mode != "") End(server, o, now, "stop"); AIPlayerSpikeMod.Reply("[시험용] rprobe 멈춤"); return; }
        if (mode == "move") { Log(MoveText(server, player)); AIPlayerSpikeMod.Reply("[시험용] " + MoveText(server, player)); return; }
        if (mode == "mana") { Log(ManaText(server, player) + " held=" + HeldText(server, player)); AIPlayerSpikeMod.Reply("[시험용] " + ManaText(server, player)); return; }
        if (mode != "walk" && mode != "foe" && mode != "swap") { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai <멤버> rprobe walk|foe|swap|mana|stop [인자] (hold on 상태에서)"); return; }
        if (!AIAgent.Cur.Hold) { AIPlayerSpikeMod.Reply("[시험용] rprobe는 hold on 상태에서만 돈다"); Log($"{mode} refused: not held"); return; }
        if (_st.TryGetValue(id, out var was) && was.Mode != "") End(server, was, now, "restart");
        var s = new St { Mode = mode, Start = now, Player = player };
        s.RSlot = RangedSlot(server, player, out s.RName);
        s.MSlot = MeleeSlot(server, player, out s.MName);
        if (s.RSlot < 0) { AIPlayerSpikeMod.Reply("[시험용] 핫바에 원거리 무기가 없음"); Log($"{mode} refused: no ranged weapon in the hotbar"); return; }
        if (mode == "swap" && s.MSlot < 0) { AIPlayerSpikeMod.Reply("[시험용] 핫바에 근접 무기가 없음"); Log("swap refused: no melee weapon in the hotbar"); return; }
        if (mode == "walk")
        {
            s.Until = now + Num("secs", 0, 40f);
            s.Aim = kv.TryGetValue("aim", out var a) ? a.ToLowerInvariant() : "fwd";
            s.Press = kv.TryGetValue("press", out var p) ? p.ToLowerInvariant() : "hold";
            s.Leg = math.clamp(Num("leg", 99, 1.6f), 0.8f, 4f);
            if (kv.TryGetValue("axis", out var ax) && ax.ToLowerInvariant() == "z") s.Axis = new float2(0f, 1f);
        }
        else if (mode == "foe") { s.Until = now + Num("secs", 0, 30f); s.Lead = Num("lead", 1, 0f) > 0.5f; }
        else
        {
            s.Reps = (int)math.clamp(Num("reps", 0, 5f), 1f, 20f);
            string dl = kv.TryGetValue("delays", out var d) ? d : "pre,0,0.1,0.3,0.6";
            foreach (var w in dl.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) s.Delays.Add(w.Trim().ToLowerInvariant());
            if (s.Delays.Count == 0) s.Delays.Add("0");
            s.Until = now + 15f + s.Reps * s.Delays.Count * 4f;
        }
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents) s.Old.Add(e);
        }
        catch { }
        s.Dur0 = Dur(server, player, s.RSlot); s.Mana0 = Mana(server, player); s.Rate = AIMotion.TickRate(server);
        _st[id] = s;
        Log($"{mode} start args='{string.Join(" ", parts, 3, math.max(0, parts.Length - 3))}' ranged=slot{s.RSlot}:{s.RName} melee={(s.MSlot >= 0 ? $"slot{s.MSlot}:{s.MName}" : "-")} dur={s.Dur0} {ManaText(server, player)} {MoveText(server, player)} rangedCooldownData={RangedCooldownData(server, player, s.RSlot)} tickRate={AICombat_TickRate(server)} at=({AIBody.Pos(server, player).x:F2},{AIBody.Pos(server, player).z:F2}) secs={s.Until - now:F0}");
        AIPlayerSpikeMod.Reply($"[시험용] rprobe {mode} 시작 ({s.RName})");
    }

    private static uint AICombat_TickRate(World server) => AIMotion.TickRate(server);

    // ------------------------------------------------------------------ every frame (held)
    public static BodyInput Tick(World server, Entity player, float now)
    {
        var s = _st[AIAgent.Cur.Id ?? ""];
        var bi = BodyInput.Idle;
        try
        {
            if (now >= s.Until) { End(server, s, now, "time"); return bi; }
            var em = server.EntityManager;
            if (!em.Exists(player) || em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0) { End(server, s, now, "down"); return bi; }
            Sense(server, player, s, now);
            if (s.Mode == "walk") bi = Walk(server, player, s, now);
            else if (s.Mode == "foe") bi = Foe(server, player, s, now);
            else bi = Swap(server, player, s, now);
            if (bi.primary && !s.HoldingPrimary) { s.PressStart = now; s.PressCounted = false; }
            s.HoldingPrimary = bi.primary;
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("RPROBE tick failed", ex); End(server, s, now, "error:" + ex.GetType().Name); bi = BodyInput.Idle; }
        return bi;
    }

    // ---- my speed (over the last 0.1 s of server positions) and my projectiles
    private static void Sense(World server, Entity player, St s, float now)
    {
        var em = server.EntityManager;
        var me = em.GetComponentData<LocalTransform>(player).Position.xz;
        s.Trail.Add((now, me));
        while (s.Trail.Count > 2 && now - s.Trail[1].t > 0.12f) s.Trail.RemoveAt(0);
        float dt = now - s.Trail[0].t;
        s.Speed = dt >= 0.05f ? math.distance(me, s.Trail[0].p) / dt : s.Speed;
        uint tick = ServerTick(server, out _);
        float rate = AIMotion.TickRate(server);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (s.Old.Contains(e)) continue;
                var p = em.GetComponentData<LocalTransform>(e).Position.xz;
                bool dead = em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0;
                if (!s.Live.TryGetValue(e, out var sh))
                {
                    if (dead || !em.HasComponent<OwnerReferenceCD>(e) || em.GetComponentData<OwnerReferenceCD>(e).owner != player) { s.Old.Add(e); continue; }
                    sh = new Shot { E = e, N = ++s.Shots, SeenAt = now, Tick0 = tick, TickLast = tick, First = p, Last = p, Me = me, Target = s.Target };
                    sh.Id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                    sh.TargetHp0 = Hp(em, s.Target); sh.DAtSeen = s.Target != Entity.Null ? s.FoeD : -1f;
                    s.Live[e] = sh;
                    float gap = s.LastShotAt >= 0f ? now - s.LastShotAt : -1f;
                    bool held = s.HoldingPrimary && s.LastShotWhileHeld && gap > 0f && gap < 3f;
                    if (held) s.Intervals.Add(gap);
                    float p2s = s.HoldingPrimary && !s.PressCounted && s.PressStart >= 0f ? now - s.PressStart : -1f;
                    if (p2s >= 0f) { s.PressCounted = true; s.PressToShot.Add(p2s); }
                    s.LastShotAt = now; s.LastShotWhileHeld = s.HoldingPrimary;
                    float dirDeg = float.NaN; try { dirDeg = math.degrees(em.GetComponentData<ProjectileCD>(e).directionRadians); } catch { }
                    Log($"shotseen n={sh.N} id={sh.Id} at=({p.x:F2},{p.y:F2}) me=({me.x:F2},{me.y:F2}) off={math.distance(me, p):F2} dirDeg={F(dirDeg, "F1")} tick={tick} gap={F(gap, "F3")}{(held ? "(held)" : "")} pressToShot={F(p2s, "F3")} mySpeed={s.Speed:F2} dur={Dur(server, player, s.RSlot)} mana={Mana(server, player)}{(s.Target != Entity.Null ? $" target=e:{s.Target.Index} d={s.FoeD:F2}" : "")}");
                }
                sh.SeenFrame = Time.frameCount;
                if (tick > sh.TickLast) { float d = math.distance(p, sh.Last), ddt = (tick - sh.TickLast) / rate; if (ddt > 0f && sh.V.Count < 400) sh.V.Add(d / ddt); sh.TickLast = tick; }
                sh.Last = p;
                try
                {
                    var h = em.GetComponentData<ProjectileCD>(e).lastHitEnemy;
                    if (h != Entity.Null && sh.Hit == "none")
                    {
                        h = AIJumpRead.Resolve(em, h);
                        sh.HitTarget = h == sh.Target && h != Entity.Null;
                        sh.Hit = em.Exists(h) && em.HasComponent<ObjectDataCD>(h) ? em.GetComponentData<ObjectDataCD>(h).objectID.ToString() : "e:" + h.Index;
                    }
                }
                catch { }
                if (dead) { s.Live.Remove(e); s.Old.Add(e); sh.EndAt = now; sh.EndHow = "health0"; s.Ending.Add(sh); }
            }
        }
        List<Entity> gone = null;
        foreach (var kv in s.Live) if (kv.Value.SeenFrame != Time.frameCount) (gone ??= new List<Entity>()).Add(kv.Key);
        if (gone != null) foreach (var g in gone) { var sh = s.Live[g]; s.Live.Remove(g); s.Old.Add(g); sh.EndAt = now; sh.EndHow = "gone"; s.Ending.Add(sh); }
        for (int i = s.Ending.Count - 1; i >= 0; i--)
        {
            var sh = s.Ending[i];
            if (now - sh.EndAt < 0.3f) continue;
            s.Ending.RemoveAt(i);
            ShotEnd(server, s, sh, rate);
        }
    }

    private static void ShotEnd(World server, St s, Shot sh, float rate)
    {
        var em = server.EntityManager;
        float v = Median(sh.V); if (!float.IsNaN(v)) s.ProjV.Add(v);
        int hpNow = Hp(em, sh.Target);
        string fate = sh.Target == Entity.Null ? "-" : sh.HitTarget ? "hit" : sh.Hit != "none" ? "other" : "miss";
        Log($"shotend n={sh.N} id={sh.Id} end={sh.EndHow} flight={(sh.TickLast - sh.Tick0) / rate:F2}s path={math.distance(sh.First, sh.Last):F2} offFromMe={math.distance(sh.Me, sh.Last):F2} v={F(v)} last=({sh.Last.x:F2},{sh.Last.y:F2}) lastHitEnemy={sh.Hit} dAtSeen={F(sh.DAtSeen)} targetHp={sh.TargetHp0}->{hpNow} fate={fate}");
        if (s.Mode == "foe" && sh.Target != Entity.Null)
        {
            int b = sh.DAtSeen < 0f ? -1 : math.min(6, (int)(sh.DAtSeen / 2f));
            s.FoeShots++; if (fate == "hit") s.FoeHits++; else if (fate == "other") s.FoeOther++; else s.FoeMiss++;
            if (b >= 0) { s.BandShots[b]++; if (fate == "hit") s.BandHits[b]++; }
        }
    }

    // ------------------------------------------------------------------ M3: walk
    private static BodyInput Walk(World server, Entity player, St s, float now)
    {
        var em = server.EntityManager;
        var bi = BodyInput.Idle; bi.slot = s.RSlot;
        bool ready = AIBody.HeldHotbarSlot(em, player) == s.RSlot;
        float t = now - s.Start;
        if (t < 3f)
        {
            bi.face = s.Axis; bi.aim = true; bi.hasPoint = true; bi.point = em.GetComponentData<LocalTransform>(player).Position.xz + s.Axis * 6f;
            bi.primary = ready && t >= 0.5f;
            return bi;
        }
        int leg = (int)((t - 3f) / s.Leg);
        if (leg != s.LegN) { FlushLeg(s); NewLeg(s, leg, now); }
        float lt = now - s.LegStart;
        bi.move = s.LegDir;
        float2 aim = s.Aim == "back" ? -s.LegDir : s.Aim == "side" ? new float2(-s.LegDir.y, s.LegDir.x) : s.LegDir;
        bi.face = aim; bi.aim = true; bi.hasPoint = true; bi.point = em.GetComponentData<LocalTransform>(player).Position.xz + aim * 6f;
        if (s.LegShoot && ready)
        {
            if (s.Press == "one") bi.primary = lt >= 0.35f && s.Shots == s.LegShots0;
            else bi.primary = true;
            if (bi.primary && s.LegPressAt < 0f) s.LegPressAt = lt;
            if (s.LegShotAt < 0f && s.Shots > s.LegShots0) s.LegShotAt = lt;
        }
        if (lt >= 0.3f)
        {
            s.LegV.Add((lt, s.Speed));
            var mp = em.GetComponentData<LocalTransform>(player).Position.xz; uint tk = ServerTick(server, out _);
            if (s.LegT0 < 0f) { s.LegT0 = lt; s.LegP0 = mp; s.LegTick0 = tk; }
            if (math.distance(mp, s.LegP1) > 1e-4f || s.LegTick1 == 0) { s.LegT1 = lt; s.LegP1 = mp; s.LegTick1 = tk; }   // the last frame the server moved me
        }
        return bi;
    }

    private static void NewLeg(St s, int leg, float now)
    {
        s.LegN = leg; s.LegStart = now; s.LegShoot = (leg / 2) % 2 == 1; s.LegDir = leg % 2 == 0 ? s.Axis : -s.Axis;
        s.LegV.Clear(); s.LegT0 = -1f; s.LegTick1 = 0; s.LegShots0 = s.Shots; s.LegPressAt = -1f; s.LegShotAt = -1f;
    }

    private static void FlushLeg(St s)
    {
        if (s.LegN < 0 || s.LegV.Count < 3) return;
        var vs = new List<float>(); float vmin = float.MaxValue, vmax = 0f;
        foreach (var x in s.LegV) { vs.Add(x.v); vmin = math.min(vmin, x.v); vmax = math.max(vmax, x.v); }
        float med = Median(vs);
        float baseW = s.WalkV.Count > 0 ? Median(s.WalkV) : float.NaN;
        string slow = "";
        float dist = math.distance(s.LegP0, s.LegP1);
        float meanT = s.LegT1 > s.LegT0 ? dist / (s.LegT1 - s.LegT0) : float.NaN, meanK = s.LegTick1 > s.LegTick0 ? dist / ((s.LegTick1 - s.LegTick0) / s.Rate) : float.NaN;
        if (!s.LegShoot && !float.IsNaN(meanK)) s.WalkMean.Add(meanK);
        if (!s.LegShoot) s.WalkV.Add(med);
        else
        {
            s.ShootV.Add(med);
            if (!float.IsNaN(baseW))
            {
                float from = -1f, to = -1f; float th = 0.9f * baseW;
                foreach (var x in s.LegV) if (x.v < th) { if (from < 0f) from = x.t; to = x.t; }
                float rel = s.LegShotAt >= 0f ? s.LegShotAt : s.LegPressAt;
                float secs = from >= 0f ? to - from + 0.0167f : 0f;
                if (s.Press == "one" && s.LegShotAt >= 0f)
                {
                    s.SlowSecs.Add(secs); if (from >= 0f) s.SlowFrom.Add(from - s.LegShotAt); s.VMinRatio.Add(vmin / baseW);
                }
                var prof = new StringBuilder();
                for (float b = 0.3f; b < s.Leg; b += 0.1f)
                {
                    var bin = new List<float>(); foreach (var x in s.LegV) if (x.t >= b && x.t < b + 0.1f) bin.Add(x.v);
                    if (bin.Count > 0) { if (prof.Length > 0) prof.Append(','); prof.Append($"{b:F1}:{Median(bin):F1}"); }
                }
                slow = $" base={baseW:F2} slowFrom={F(from)} slowTo={F(to)} slowSecs={secs:F2} rel={F(rel)} vMin/base={vmin / baseW:F2} prof=[{prof}]";
            }
        }
        Log($"leg n={s.LegN} kind={(s.LegShoot ? "shoot" : "walk")} dir=({s.LegDir.x:F0},{s.LegDir.y:F0}) aim={s.Aim} press={(s.LegShoot ? s.Press : "-")} v={med:F2} vMin={vmin:F2} vMax={vmax:F2} samples={vs.Count} mean={F(meanK)}/tick({F(meanT)}/frame; {dist:F2} tiles over {s.LegTick1 - s.LegTick0} ticks) shots={s.Shots - s.LegShots0} pressAt={F(s.LegPressAt)} shotAt={F(s.LegShotAt)}{slow}");
    }

    // ------------------------------------------------------------------ M4: foe
    private static BodyInput Foe(World server, Entity player, St s, float now)
    {
        var em = server.EntityManager;
        var me = em.GetComponentData<LocalTransform>(player).Position.xz;
        var bi = BodyInput.Idle; bi.slot = s.RSlot;
        // the nearest live enemy within 25 tiles
        Entity best = Entity.Null; float bd = 25f; float2 bp = float2.zero;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                var p = em.GetComponentData<LocalTransform>(e).Position.xz; float d = math.distance(p, me);
                if (d < bd) { bd = d; best = e; bp = p; }
            }
        if (best != s.Target) { s.Target = best; s.SampleAt = -99f; s.FoeVel = float2.zero; s.FoeRadialV = float.NaN; s.FoeGroundV = float.NaN; if (best != Entity.Null) Log($"target e:{best.Index} {Name(em, best)} d={bd:F2}"); }
        if (best == Entity.Null) { s.FoeD = -1f; return bi; }
        s.FoePos = bp; s.FoeD = bd;
        s.FoePhase = FoePhaseOf(server, best, out float cdLeft);
        if (now - s.SampleAt >= 0.2f)
        {
            if (s.SampleAt > 0f)
            {
                float dt = now - s.SampleAt;
                s.FoeVel = (bp - s.SamplePos) / dt; s.FoeGroundV = math.length(s.FoeVel); s.FoeRadialV = (s.SampleD - bd) / dt;
                Log($"chase e={best.Index} d={s.SampleD:F2}->{bd:F2} secs={dt:F2} radialV={s.FoeRadialV:F2} groundV={s.FoeGroundV:F2} phase={s.FoePhase} cdLeft={F(cdLeft)}");
                if (s.FoeRadialV > 0.3f && bd > 1.8f && s.FoePhase != "attack")
                {
                    if (!s.ChaseRadial.TryGetValue(s.FoePhase, out var l1)) s.ChaseRadial[s.FoePhase] = l1 = new List<float>();
                    if (!s.ChaseGround.TryGetValue(s.FoePhase, out var l2)) s.ChaseGround[s.FoePhase] = l2 = new List<float>();
                    l1.Add(s.FoeRadialV); l2.Add(s.FoeGroundV);
                }
            }
            s.SampleAt = now; s.SamplePos = bp; s.SampleD = bd;
        }
        float2 aimAt = bp;
        if (s.Lead)
        {
            float vp = s.ProjV.Count > 0 ? Median(s.ProjV) : 15f;
            float2 lead = s.FoeVel * (bd / math.max(1f, vp));
            if (math.length(lead) > 1.5f) lead = math.normalize(lead) * 1.5f;
            aimAt = bp + lead;
        }
        bi.face = math.normalizesafe(aimAt - me, new float2(1f, 0f)); bi.aim = true; bi.hasPoint = true; bi.point = aimAt;
        bool ready = AIBody.HeldHotbarSlot(em, player) == s.RSlot;
        float rcd = SharedLeft(server, player, SyncedSharedCooldownType.RangeWeaponSlot, out _);
        bool shotPending = s.HoldingPrimary && !s.PressCounted && now - s.PressStart < 0.5f;
        bi.primary = ready && (shotPending || rcd <= 0f);
        if (bi.primary && !s.HoldingPrimary) Log($"press e={best.Index} d={bd:F2} foePhase={s.FoePhase} foeCdLeft={F(cdLeft)} radialV={F(s.FoeRadialV)} groundV={F(s.FoeGroundV)} lateralV={F(Lateral(s.FoeVel, bp - me))} lead={(s.Lead ? 1 : 0)} aim=({aimAt.x:F2},{aimAt.y:F2}) hp={Hp(em, best)}");
        return bi;
    }

    private static float Lateral(float2 v, float2 line)
    {
        var n = math.normalizesafe(line); if (math.lengthsq(n) < 1e-6f) return float.NaN;
        return math.abs(v.x * -n.y + v.y * n.x);
    }

    private static string FoePhaseOf(World server, Entity e, out float cdLeft)
    {
        cdLeft = -1f;
        var em = server.EntityManager;
        try
        {
            if (em.HasComponent<StateInfoCD>(e))
            {
                var cur = em.GetComponentData<StateInfoCD>(e).currentState;
                if (cur == StateID.MeleeAttack || cur == StateID.MeleeAttackContinuous) return "attack";
            }
            if (em.HasComponent<AttackCooldownTimerCD>(e))
            {
                var t = em.GetComponentData<AttackCooldownTimerCD>(e).Value;
                if (t.isRunning)
                {
                    double simNow = AIBlastWatch.SimNow(server, out _);   // clockfix: the clock the enemies' timers run on
                    cdLeft = math.max(0f, t.GetRemainingTime(simNow)); if (cdLeft > 0f) return "cooldown";
                }
                else cdLeft = 0f;
            }
        }
        catch { return "?"; }
        return "ready";
    }

    // ------------------------------------------------------------------ M6: swap
    private static BodyInput Swap(World server, Entity player, St s, float now)
    {
        var em = server.EntityManager;
        var bi = BodyInput.Idle;
        var me = em.GetComponentData<LocalTransform>(player).Position.xz;
        bi.face = new float2(1f, 0f); bi.aim = true; bi.hasPoint = true; bi.point = me + new float2(3f, 0f);
        int held = AIBody.HeldHotbarSlot(em, player);
        string dl = s.Delays[s.Trial % s.Delays.Count];
        float delay = dl == "pre" ? -1f : float.TryParse(dl, NumberStyles.Float, Inv, out float dv) ? dv : 0f;
        float rate = AIMotion.TickRate(server);
        switch (s.Stage)
        {
            case 0:   // prepare: the bow in hand, every cooldown over, 0.8 s quiet
            {
                bi.slot = s.RSlot;
                if (s.Trial >= s.Reps * s.Delays.Count) { SwapSummary(s); End(server, s, now, "done"); return BodyInput.Idle; }
                bool quiet = held == s.RSlot && SharedLeft(server, player, SyncedSharedCooldownType.RangeWeaponSlot, out _) <= 0f && SharedLeft(server, player, SyncedSharedCooldownType.MeleeWeaponSlot, out _) <= 0f && GlobalLeft(server, player) <= 0f;
                if (!quiet) s.StageAt = now;
                if (quiet && now - s.StageAt >= 0.8f) { s.Stage = 1; s.StageAt = now; s.ShotAt = -1f; s.SetAt = -1f; s.HeldAt = -1f; s.SwingAt = -1f; s.ShotsAtSet = s.Shots; SharedLeft(server, player, SyncedSharedCooldownType.MeleeWeaponSlot, out s.MeleeStart0); }
                return bi;
            }
            case 1:   // the bow's press until its projectile (pre: the hand changes 0.05 s into the press)
            {
                bi.slot = s.RSlot; bi.primary = true;
                if (s.ShotAt < 0f && s.Shots > s.ShotsAtSet) s.ShotAt = now;
                bool go = delay < 0f ? now - s.StageAt >= 0.05f && s.Shots == s.ShotsAtSet : s.ShotAt >= 0f && now - s.ShotAt >= delay;
                if (delay < 0f && s.Shots > s.ShotsAtSet && s.SetAt < 0f) { s.SetNote = "preTooLate(the shot came first)"; go = true; }
                if (go)
                {
                    s.Stage = 2; s.SetAt = now; s.ShotsAtSet = s.Shots; s.ShotAfterSet = false;
                    float rcd = SharedLeft(server, player, SyncedSharedCooldownType.RangeWeaponSlot, out _), gcd = GlobalLeft(server, player);
                    s.SetNote = (s.SetNote != "" ? s.SetNote + " " : "") + $"bowCdLeft={rcd:F3} globalCdLeft={gcd:F3} sinceShot={(s.ShotAt >= 0f ? (now - s.ShotAt).ToString("F3", Inv) : "-")} mySpeed={s.Speed:F2}";
                    bi.slot = s.MSlot;
                }
                else if (now - s.StageAt > 2f) { Log($"swap n={s.Trial} t={dl} no shot within 2 s of the press"); s.Trial++; s.Stage = 0; s.StageAt = now; s.SetNote = ""; }
                return bi;
            }
            case 2:   // the melee hand with the primary held: when it is in the hand, when its swing starts
            {
                bi.slot = s.MSlot; bi.primary = true;
                if (s.Shots > s.ShotsAtSet) s.ShotAfterSet = true;
                if (s.HeldAt < 0f && held == s.MSlot) s.HeldAt = now;
                SharedLeft(server, player, SyncedSharedCooldownType.MeleeWeaponSlot, out uint st0);
                if (s.SwingAt < 0f && st0 != 0 && st0 != s.MeleeStart0) s.SwingAt = now;
                bool done = s.SwingAt >= 0f && now - s.SwingAt >= 0.15f;
                if (done || now - s.SetAt > 1.5f)
                {
                    float ha = s.HeldAt >= 0f ? s.HeldAt - s.SetAt : float.NaN, sa = s.SwingAt >= 0f ? s.SwingAt - s.SetAt : float.NaN;
                    bool blocked = s.SwingAt < 0f || sa > 0.5f;
                    Log($"swap n={s.Trial} t={dl} heldAfter={F(ha, "F3")}s({F(ha * rate, "F1")}t) swingAfter={F(sa, "F3")}s({F(sa * rate, "F1")}t) blocked05={(blocked ? 1 : 0)} shotAfterSwap={(s.ShotAfterSet ? 1 : 0)} {s.SetNote}");
                    Add(s.HeldAfter, dl, ha); Add(s.SwingAfter, dl, sa); if (blocked) { s.Blocked.TryGetValue(dl, out int c); s.Blocked[dl] = c + 1; }
                    s.Stage = 3; s.StageAt = now; s.SetNote = ""; s.HeldAt = -1f; s.ShotsAtSet = s.Shots;
                    bi.slot = s.RSlot; bi.primary = true;
                    s.SetNote = $"atBack: bowCdLeft={SharedLeft(server, player, SyncedSharedCooldownType.RangeWeaponSlot, out _):F3} meleeCdLeft={SharedLeft(server, player, SyncedSharedCooldownType.MeleeWeaponSlot, out _):F3} globalCdLeft={GlobalLeft(server, player):F3}";
                }
                return bi;
            }
            default:   // 3: back to the bow with the primary held: when it is in the hand, when its projectile comes
            {
                bi.slot = s.RSlot; bi.primary = true;
                if (s.HeldAt < 0f && held == s.RSlot) s.HeldAt = now;
                bool shot = s.Shots > s.ShotsAtSet;
                if (shot || now - s.StageAt > 2f)
                {
                    float ha = s.HeldAt >= 0f ? s.HeldAt - s.StageAt : float.NaN, sa = shot ? now - s.StageAt : float.NaN;
                    Log($"swapback n={s.Trial} t={dl} heldAfter={F(ha, "F3")}s shotAfter={F(sa, "F3")}s({F(sa * rate, "F1")}t) {s.SetNote}");
                    if (!float.IsNaN(ha)) s.BackHeld.Add(ha); if (!float.IsNaN(sa)) s.BackShot.Add(sa);
                    s.Trial++; s.Stage = 0; s.StageAt = now; s.SetNote = "";
                    bi.primary = false;
                }
                return bi;
            }
        }
    }

    private static void Add(Dictionary<string, List<float>> d, string k, float v) { if (float.IsNaN(v)) return; if (!d.TryGetValue(k, out var l)) d[k] = l = new List<float>(); l.Add(v); }

    private static void SwapSummary(St s)
    {
        var sb = new StringBuilder();
        foreach (var d in s.Delays)
        {
            s.HeldAfter.TryGetValue(d, out var h); s.SwingAfter.TryGetValue(d, out var w); s.Blocked.TryGetValue(d, out int b);
            sb.Append($" t={d}:held={Med(h)} swing={Med(w)} n={(w != null ? w.Count : 0)} blocked05={b}");
        }
        Log($"swap end{sb} back: held={Med(s.BackHeld)} shot={Med(s.BackShot)} n={s.BackShot.Count}");
    }

    // ------------------------------------------------------------------ end
    private static void End(World server, St s, float now, string why)
    {
        if (s.Mode == "") return;
        string mode = s.Mode;
        try
        {
            if (mode == "walk")
            {
                FlushLeg(s);
                float w = Median(s.WalkV), sh = Median(s.ShootV);
                Log($"walk end why={why} walkMean={Med(s.WalkMean)} (by ticks) walkOnly={F(w)} (legs {s.WalkV.Count}) shooting={F(sh)} (legs {s.ShootV.Count}) kBow={(float.IsNaN(w) || float.IsNaN(sh) ? "-" : (sh / w).ToString("F2", Inv))} aim={s.Aim} press={s.Press} shotLen(slowSecs med)={Med(s.SlowSecs)} slowFromShot={Med(s.SlowFrom)} vMin/base={Med(s.VMinRatio)} (n {s.SlowSecs.Count}) interval={Med(s.Intervals)} (n {s.Intervals.Count}, {MinMax(s.Intervals)}) pressToShot={Med(s.PressToShot)} (n {s.PressToShot.Count}) projV={Med(s.ProjV)} shots={s.Shots} dur={s.Dur0}->{Dur(server, s.Player, s.RSlot)} mana={s.Mana0}->{Mana(server, s.Player)}");
            }
            else if (mode == "foe")
            {
                var sb = new StringBuilder(); string[] names = { "0-2", "2-4", "4-6", "6-8", "8-10", "10-12", "12+" };
                for (int i = 0; i < 7; i++) if (s.BandShots[i] > 0) sb.Append($"{(sb.Length > 0 ? "," : "")}{names[i]}:{s.BandHits[i]}/{s.BandShots[i]}");
                var ch = new StringBuilder();
                foreach (var kv in s.ChaseRadial) ch.Append($" {kv.Key}:radial={Med(kv.Value)} ground={Med(s.ChaseGround[kv.Key])} n={kv.Value.Count}({MinMax(kv.Value)})");
                Log($"foe end why={why} shots={s.FoeShots} hits={s.FoeHits} other={s.FoeOther} miss={s.FoeMiss} bands=[{sb}] lead={(s.Lead ? 1 : 0)} chase:{ch} interval={Med(s.Intervals)} projV={Med(s.ProjV)} dur={s.Dur0}->{Dur(server, s.Player, s.RSlot)}");
            }
            else if (mode == "swap" && why != "done") SwapSummary(s);
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("RPROBE end failed", ex); }
        s.Mode = "";
        Log($"{mode} stopped why={why} after {now - s.Start:F1}s");
    }

    // ------------------------------------------------------------------ reads
    private static uint ServerTick(World server, out bool ok)
    {
        ok = false;
        try
        {
            using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                if (q.CalculateEntityCount() == 1) { var nt = q.GetSingleton<Unity.NetCode.NetworkTime>(); if (nt.ServerTick.IsValid) { ok = true; return nt.ServerTick.TickIndexForValidTick; } }
        }
        catch { }
        return 0;
    }

    // seconds left of a shared cooldown slot (0 none) and its start tick
    private static float SharedLeft(World server, Entity player, SyncedSharedCooldownType type, out uint startTick)
    {
        startTick = 0;
        var em = server.EntityManager;
        if (!em.HasBuffer<SyncedPlayerSharedCooldownTimersCD>(player)) return -1f;
        var b = em.GetBuffer<SyncedPlayerSharedCooldownTimersCD>(player, true);
        int i = (int)type; if (i < 0 || i >= b.Length) return -1f;
        var t = b[i].cooldown;
        startTick = t.startTick.SerializedData;
        if (!t.isRunning) return 0f;
        try
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                if (q.CalculateEntityCount() == 1)
                {
                    var tick = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
                    int rem = (int)t.targetTicks - t.GetElapsedTicks(tick);
                    return math.max(0, rem) / (float)AIMotion.TickRate(server);
                }
        }
        catch { }
        return -1f;
    }

    // seconds left of the player's own attack cooldown (PlayerAttackCooldownCD: min(item cooldown, 0.5) after any use —
    // decompiled EquipmentSlot.StartCooldownForItem; EquipmentUpdateSystem lets no slot's generic UpdateEquipment run while it runs)
    private static float GlobalLeft(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasComponent<PlayerAttackCooldownCD>(player)) return -1f;
        var t = em.GetComponentData<PlayerAttackCooldownCD>(player).cooldown;
        if (!t.isRunning) return 0f;
        try
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                if (q.CalculateEntityCount() == 1) { int rem = (int)t.targetTicks - t.GetElapsedTicks(q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick); return math.max(0, rem) / (float)AIMotion.TickRate(server); }
        }
        catch { }
        return -1f;
    }

    private static int RangedSlot(World server, Entity player, out string name) => SlotWhere(server, player, t => AIHandCapabilities.IsDistanceWeapon(t), out name);
    private static int MeleeSlot(World server, Entity player, out string name) => SlotWhere(server, player, t => t == "MeleeWeapon", out name);
    private static int SlotWhere(World server, Entity player, Func<string, bool> ok, out string name)
    {
        name = "";
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int held = AIBody.HeldHotbarSlot(em, player);
        int first = -1;
        for (int i = 0; i < 10 && i < buf.Length; i++)
        {
            if (buf[i].objectID == ObjectID.None || PlayerController.ItemIsBroken(buf[i].objectData)) continue;
            var info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || !ok(info.objectType.ToString())) continue;
            if (i == held) { name = buf[i].objectID.ToString(); return i; }
            if (first < 0) { first = i; name = buf[i].objectID.ToString(); }
        }
        return first;
    }

    private static string RangedCooldownData(World server, Entity player, int slot)
    {
        try
        {
            var buf = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player, true);
            bool ok = AIVitals.WeaponData(server, buf[slot].objectID, out int dmg, out float cd, buf[slot].variation);
            return $"{cd.ToString("F2", Inv)}s dmg={(ok ? dmg.ToString(Inv) : "?")}";
        }
        catch { return "?"; }
    }

    private static int Dur(World server, Entity player, int slot)
    {
        try { var em = server.EntityManager; if (slot < 0 || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1; var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true); return slot < buf.Length ? buf[slot].amount : -1; }
        catch { return -1; }
    }

    private static int Mana(World server, Entity player)
    {
        try { var em = server.EntityManager; return em.HasComponent<ManaCD>(player) ? em.GetComponentData<ManaCD>(player).mana : -1; } catch { return -1; }
    }

    // the walk's own numbers (decompiled PlayerVelocityCalculationSystem / Walk.cs: velocity = direction × PlayerMovementCD.movementSpeed ×
    // max(0.1, 1 + ConditionEffect.MovementSpeed / 1000)): the summed movement speed effect, the movement speed, the running conditions
    private static string MoveText(World server, Entity player)
    {
        var em = server.EntityManager; var sb = new StringBuilder();
        try { sb.Append($"moveSpeedEffect={EntityUtility.GetConditionEffectValue(ConditionEffect.MovementSpeed, player, em.World)}"); } catch (Exception ex) { sb.Append("moveSpeedEffect=?(" + ex.GetType().Name + ")"); }
        try { if (em.HasComponent<PlayerMovementCD>(player)) sb.Append($" movementSpeed={em.GetComponentData<PlayerMovementCD>(player).movementSpeed:F3}"); } catch { }
        try
        {
            var c = new List<string>();
            foreach (var rc in AIItems.RunningConditions(server, player)) c.Add($"{rc.id}:{rc.value}");
            sb.Append($" conds=[{string.Join(",", c)}]");
        }
        catch { }
        return sb.ToString();
    }

    private static string ManaText(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasComponent<ManaCD>(player)) return "mana=none(no ManaCD on the player)";
            var m = em.GetComponentData<ManaCD>(player);
            return $"mana={m.mana} maxMana={m.maxMana} accumulated={m.accumulatedMana:F2} unlimited={(m.isUnlimited ? 1 : 0)} delay={(m.delay ? 1 : 0)} regenRunning={(m.manaRegenTimer.isRunning ? 1 : 0)} reducedRegenRunning={(m.reducedManaRegenTimer.isRunning ? 1 : 0)}";
        }
        catch (Exception ex) { return "mana=unread(" + ex.GetType().Name + ")"; }
    }

    private static string HeldText(World server, Entity player)
    {
        try { var em = server.EntityManager; if (!em.HasComponent<EquippedObjectCD>(player)) return "-"; var e = em.GetComponentData<EquippedObjectCD>(player); return $"slot{e.equippedSlotIndex}:{e.containedObject.objectID}"; }
        catch { return "?"; }
    }

    private static int Hp(EntityManager em, Entity e) => e != Entity.Null && em.Exists(e) && em.HasComponent<HealthCD>(e) ? em.GetComponentData<HealthCD>(e).health : -1;
    private static string Name(EntityManager em, Entity e) => em.Exists(e) && em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "e:" + e.Index;

    private static float Median(List<float> l)
    {
        if (l == null || l.Count == 0) return float.NaN;
        var c = new List<float>(l); c.Sort();
        return c.Count % 2 == 1 ? c[c.Count / 2] : 0.5f * (c[c.Count / 2 - 1] + c[c.Count / 2]);
    }
    private static string Med(List<float> l) => l == null || l.Count == 0 ? "-" : Median(l).ToString("F3", Inv);
    private static string MinMax(List<float> l)
    {
        if (l == null || l.Count == 0) return "-";
        float a = float.MaxValue, b = float.MinValue; foreach (var x in l) { a = math.min(a, x); b = math.max(b, x); }
        return $"min {a:F3} max {b:F3}";
    }
}
