// Charge state read once a frame for the combat script and its measurement logs.
// Source of the reading: the stage-0 probe (combat-s0 AIBruteProbe.cs): StateInfoCD.currentState == Charge and
// ChargeAttackStateCD.internalState / targetEntity / targetDirection / chargeConnected / cooldownTimer. Phase lengths are
// counted in server ticks seen by this watch (the timers read outside the system were ~0.14 s off, 2-측정.md §3 — read then
// with the world clock World.Time.ElapsedTime; since clockfix 2026-11-13 cooldownTimer is read with the simulation clock
// AIBlastWatch.SimNow, the clock the game starts and judges it on).
// When it runs (review F1, 4-독립검수.md): once per frame from the decision loop of a character whose AI is on (AIBrain.Tick),
// and only for chargers within AIChargeMath.WatchTiles of such a character — with the AI off nothing is read. Its state
// is cleared when the world changes.
// Logs (Player.log, sparse, measurement only: with the test switch testcmds.on, AITestSwitches.Test): CHARGE (phase
// changes, one end line per charge with the target's health, the choices made during it and the first move), BRUTE-HP
// (each health change with the vulnerability state).
using System;
using System.Collections.Generic;
using System.Text;
using Pug.UnityExtensions;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

public static class AIChargeWatch
{
    // Watches every non-boss entity with ChargeAttackStateCD within WatchTiles.
    public static bool IsCharger(EntityManager em, Entity e, ObjectID id) => !AICombatSense.IsBossEntity(em, e, id);
    // (live-2d1a-2 결함 B: the end line's HIT is AICombatCommit.WatchHit on one frame's drop — MinHit 1 counted hunger)

    private static CommitProfile ProfileOf(ObjectID id, int variation)
    {
        try
        {
            if (AIGameFacts.Monster((int)id, variation, out var gm) == GameFactsHit.Found && gm != null)
                return CommitProfile.FromFacts(gm);
        }
        catch { }
        return CommitProfile.Brute;
    }

    private static float VulnDuration(CommitProfile p) => p != null ? (p.Vulnerable > 0f ? p.Vulnerable : p.CollidePause) : AIChargeMath.Vulnerable;

    private sealed class Brute
    {
        public Entity e; public int idx; public CommitProfile profile = CommitProfile.Brute;
        public ChargePhase phase = ChargePhase.Other; public uint phaseTick; public bool seenStart;
        public uint connectTick; public uint exitTick; public bool exited;
        public int chargeN; public float antStart = -1f; public Entity target = Entity.Null; public int targetHp0 = -1;
        public int hp = -1, maxDmg = -1; public float3 pos; public float3 dir;
        public Entity curTarget = Entity.Null; public bool curTargetPlayer;
        public int targetHpLast = -1, hitDrop; public bool hitSeen;   // live-2d1a-2 결함 B: the target's health frame by frame during this charge   // review-2d1a-3 확인 2: its target now, and whether that is a player
        public readonly List<string> picks = new List<string>(); public float firstMove = -1f; public float connectRun = -1f; public float3 antPos;
        public bool cdRunning; public float cdLeft;
        public uint lastSeenFrame;
    }

    private static readonly Dictionary<Entity, Brute> _brutes = new Dictionary<Entity, Brute>();
    private static readonly List<Entity> _gone = new List<Entity>();
    private static int _frame = -1;
    private static uint _tick; private static float _rate = 20f;
    private static World _world;
    private static readonly List<V2> _ais = new List<V2>();

    public static float Seconds(uint ticks) => ticks / _rate;

    // Measurement lines only with the test switch (review F1).
    private static void MLog(string s) { if (AITestSwitches.Test) AIPlayerSpikeMod.Log(s); }

    // The world changed (or is unloading): forget every charger of the old one.
    public static void Reset(string why)
    {
        if (_brutes.Count > 0) using (AIAgent.Enter(null)) MLog($"CHARGE watch reset ({why}): forgot {_brutes.Count} charger(s)");
        _brutes.Clear(); _gone.Clear(); _frame = -1; _tick = 0; _world = null;
    }

    // Once per frame, from the decision loop of a character whose AI is on (AIBrain.Tick).
    public static void Frame(World server)
    {
        if (_frame == Time.frameCount) return;
        _frame = Time.frameCount;
        if (_world != server) { if (_world != null) Reset("world changed"); _world = server; }
        var em = server.EntityManager;
        // the characters whose AI is on (joined and walking): chargers near them only
        _ais.Clear();
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (em.Exists(p) && em.HasComponent<LocalTransform>(p)) { var x = em.GetComponentData<LocalTransform>(p).Position; _ais.Add(new V2(x.x, x.z)); }
        }
        if (_ais.Count == 0) return;
        uint tick = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
            if (q.CalculateEntityCount() == 1) { var nt = q.GetSingleton<NetworkTime>(); if (nt.ServerTick.IsValid) tick = nt.ServerTick.TickIndexForValidTick; }
        if (tick == 0) return;
        _rate = AIMotion.TickRate(server);
        _tick = tick;
        float now = Time.realtimeSinceStartup;
        double simNow = AIBlastWatch.SimNow(server, out string clock);   // clockfix: the clock cooldownTimer is started and judged on (fix13)
        float lag = (float)(AIBlastWatch.Now(server) - simNow);   // clockfix 검수 S2: world − simulation, for the CHARGE line only (not a timer read)
        using (AIAgent.Enter(null))
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<ChargeAttackStateCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                var pos = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIChargeMath.Watched(new V2(pos.x, pos.z), _ais)) continue;
                if (!AIEnemyFilter.IsHostileEnemy(em, e)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                if (!_brutes.TryGetValue(e, out var b))
                {
                    if (!IsCharger(em, e, od.objectID)) continue;
                    b = new Brute { e = e, idx = e.Index, profile = ProfileOf(od.objectID, od.variation) };
                    _brutes[e] = b;
                }
                b.lastSeenFrame = (uint)_frame;
                Sample(em, b, tick, now, simNow, clock, lag);
            }
        }
        if (_brutes.Count > 0)
        {
            _gone.Clear();
            // Forget only destroyed, dead, or out-of-range chargers so temporarily disabled entities keep their state.
            foreach (var kv in _brutes)
            {
                if (kv.Value.lastSeenFrame == (uint)_frame) continue;
                bool dead = !em.Exists(kv.Key) || (em.HasComponent<HealthCD>(kv.Key) && em.GetComponentData<HealthCD>(kv.Key).health <= 0);
                bool far = !dead && em.HasComponent<LocalTransform>(kv.Key) && !AIChargeMath.Watched(new V2(em.GetComponentData<LocalTransform>(kv.Key).Position.x, em.GetComponentData<LocalTransform>(kv.Key).Position.z), _ais);
                if (dead || far) _gone.Add(kv.Key);
            }
            foreach (var g in _gone)
            {
                using (AIAgent.Enter(null)) MLog($"CHARGE e={_brutes[g].idx} {(em.Exists(g) && !(em.HasComponent<HealthCD>(g) && em.GetComponentData<HealthCD>(g).health <= 0) ? $"left the watch (farther than {AIChargeMath.WatchTiles:F0} tiles from every AI)" : "gone (dead or removed)")}; charges {_brutes[g].chargeN}");
                _brutes.Remove(g);
            }
        }
    }

    private static void Sample(EntityManager em, Brute b, uint tick, float now, double simNow, string clock, float lag)
    {
        var c = em.GetComponentData<ChargeAttackStateCD>(b.e);
        bool inCharge = em.HasComponent<StateInfoCD>(b.e) && em.GetComponentData<StateInfoCD>(b.e).currentState == StateID.Charge;
        b.pos = em.GetComponentData<LocalTransform>(b.e).Position;
        int hp = em.HasComponent<HealthCD>(b.e) ? em.GetComponentData<HealthCD>(b.e).health : -1;
        int maxDmg = em.HasComponent<DamageReductionCD>(b.e) ? em.GetComponentData<DamageReductionCD>(b.e).maxDamagePerHit : -1;
        b.cdRunning = c.cooldownTimer.isRunning;
        if (b.antStart >= 0f && b.phase != ChargePhase.Ready && b.target != Entity.Null && em.Exists(b.target) && em.HasComponent<HealthCD>(b.target))
        {
            int th = em.GetComponentData<HealthCD>(b.target).health;
            if (b.targetHpLast >= 0 && AICombatCommit.WatchHit(b.targetHpLast - th)) { b.hitSeen = true; b.hitDrop += b.targetHpLast - th; }
            b.targetHpLast = th;
        }
        var curTgt = AIJumpRead.Resolve(em, c.targetEntity);
        b.curTarget = curTgt; b.curTargetPlayer = curTgt != Entity.Null && em.Exists(curTgt) && em.HasComponent<PlayerGhost>(curTgt);
        ChargePhase ph;
        if (!inCharge) ph = ChargePhase.Ready;
        else switch (c.internalState)
        {
            case ChargeAttackInternalState.ChargeAnticipation:
            case ChargeAttackInternalState.StartCharging: ph = ChargePhase.Anticipation; break;
            case ChargeAttackInternalState.Charging:
            case ChargeAttackInternalState.EndOfChargeAnticipation:
            case ChargeAttackInternalState.EndOfChargeAttack: ph = ChargePhase.Charging; break;
            case ChargeAttackInternalState.PendingCollided:
            case ChargeAttackInternalState.End:
            case ChargeAttackInternalState.LeaveState: ph = c.chargeConnected ? ChargePhase.Vulnerable : ChargePhase.Recover; break;
            default: ph = ChargePhase.Other; break;
        }
        if (c.cooldownTimer.isRunning)
        {
            try { b.cdLeft = c.cooldownTimer.GetRemainingTime(simNow); } catch { b.cdLeft = -1f; }
        }
        if (math.lengthsq(c.targetDirection.xz) > 1e-6f) b.dir = c.targetDirection;
        bool first = !b.seenStart;
        if (first)
        {
            b.seenStart = true; b.phase = ph; b.phaseTick = tick;
            if (ph == ChargePhase.Anticipation || ph == ChargePhase.Charging) BeginCharge(em, b, c, now);
        }
        if (ph != b.phase)
        {
            var old = b.phase;
            b.phase = ph; b.phaseTick = tick;
            if (ph == ChargePhase.Anticipation) BeginCharge(em, b, c, now);
            if (ph == ChargePhase.Vulnerable && old != ChargePhase.Vulnerable) { b.connectTick = tick; b.connectRun = math.distance(b.pos.xz, b.antPos.xz); }
            if (ph == ChargePhase.Ready && old != ChargePhase.Ready) { b.exitTick = tick; b.exited = true; End(em, b, old, now); }
            Log(em, b, old, ph, c, hp, now, clock, lag);
        }
        if (b.hp >= 0 && hp != b.hp)
            MLog($"BRUTE-HP e={b.idx} {b.hp}->{hp} vuln={(maxDmg == 0 ? 1 : 0)} phase={ph}{(ph == ChargePhase.Vulnerable ? $" vulnLeft={math.max(0f, VulnDuration(b.profile) - Seconds(tick - b.connectTick)):F2}" : "")} charge#{b.chargeN}");
        b.hp = hp; b.maxDmg = maxDmg;
    }

    private static void BeginCharge(EntityManager em, Brute b, ChargeAttackStateCD c, float now)
    {
        b.chargeN++; b.antStart = now; b.antPos = b.pos; b.target = AIJumpRead.Resolve(em, c.targetEntity); b.picks.Clear(); b.firstMove = -1f; b.connectRun = -1f;
        b.targetHp0 = b.target != Entity.Null && em.Exists(b.target) && em.HasComponent<HealthCD>(b.target) ? em.GetComponentData<HealthCD>(b.target).health : -1;
        b.targetHpLast = b.targetHp0; b.hitDrop = 0; b.hitSeen = false;
    }

    private static string Name(EntityManager em, Entity e)
    {
        if (e == Entity.Null) return "none";
        foreach (var a in AIAgent.All) if (AIPlayerSpikeMod.ServerPlayerOf(a) == e) return "AI:" + a.Name;
        return em.Exists(e) && em.HasComponent<PlayerGhost>(e) ? $"player:{e.Index}" : $"e:{e.Index}";
    }

    private static void Log(EntityManager em, Brute b, ChargePhase old, ChargePhase ph, ChargeAttackStateCD c, int hp, float now, string clock, float lag)
    {
        if (!AITestSwitches.Test) return;   // measurement only (review F1)
        var logTgt = AIJumpRead.Resolve(em, c.targetEntity);
        string tgt = Name(em, logTgt);
        float tdist = logTgt != Entity.Null && em.Exists(logTgt) && em.HasComponent<LocalTransform>(logTgt) ? math.distance(em.GetComponentData<LocalTransform>(logTgt).Position.xz, b.pos.xz) : -1f;
        MLog($"CHARGE e={b.idx} #{b.chargeN} {old}->{ph} pos=({b.pos.x:F2},{b.pos.z:F2}) dir=({b.dir.x:F2},{b.dir.z:F2}) target={tgt} dist={tdist:F2} hp={hp}{(b.antStart >= 0f && ph != ChargePhase.Ready ? $" since-anticipation={now - b.antStart:F2}" : "")}"
            + $"{(c.cooldownTimer.isRunning ? " cd=" + AIFmt.F(b.cdLeft, 2) : "")} clock={clock} lag={AIFmt.F(lag, 2)}");   // clockfix 검수 S2: the timer's clock (net | tick | world)
    }

    // One line per charge when the charge state ends: did it hit its target (the target's health dropped), did it connect,
    // the options this target chose during it (with their predictions) and its first move.
    private static void End(EntityManager em, Brute b, ChargePhase last, float now)
    {
        if (b.antStart < 0f || !AITestSwitches.Test) return;   // measurement only (review F1)
        int hp1 = b.target != Entity.Null && em.Exists(b.target) && em.HasComponent<HealthCD>(b.target) ? em.GetComponentData<HealthCD>(b.target).health : -1;
        // live-2d1a-2 결함 B: a hit = one frame's drop of a charge's size during it (AICombatCommit.WatchHit, ≥ 5) — hunger's 1~2 a tick
        // made 46 of 58 false HITs with "any drop"; 26 (iron + 7) is one
        bool hit = b.hitSeen;
        MLog($"CHARGE e={b.idx} #{b.chargeN} end: target={Name(em, b.target)} hp {b.targetHp0}->{hp1} ({(hit ? $"HIT {b.hitDrop}" : "not hit")}), connected={(b.connectRun >= 0f ? $"1 run={b.connectRun:F1}" : "0")}, lasted {now - b.antStart:F2}s; firstMove={(b.firstMove >= 0f ? $"+{b.firstMove - b.antStart:F2}s" : "-")}; picks=[{string.Join("; ", b.picks)}]");
    }

    // ---- per character

    // Zero-allocation read of an active charge anticipation/charging lane for nearby side-tell dodging.
    internal static bool TryGetActiveChargeLane(Entity brute, CommitProfile cp, out float posX, out float posY, out float dirX, out float dirY, out float laneLen, out float laneHalfW, out float leftSec)
    {
        posX = posY = dirX = dirY = laneLen = laneHalfW = 0f;
        leftSec = -1f;
        if (!_brutes.TryGetValue(brute, out var b)) return false;
        if (b.phase != ChargePhase.Anticipation && b.phase != ChargePhase.Charging) return false;
        var d = b.dir.xz;
        float dl2 = math.lengthsq(d);
        if (dl2 <= 1e-6f) return false;
        float inv = math.rsqrt(dl2);
        dirX = d.x * inv; dirY = d.y * inv;
        posX = b.pos.x; posY = b.pos.z;
        float el = Seconds(_tick - b.phaseTick);
        var prof = cp ?? b.profile ?? CommitProfile.Brute;
        float runLeft = prof.SpeedRead
            ? AIChargeMath.RunLeft(b.phase, el, prof.ChargeSpeed, prof.MaxRun)
            : 8f;
        laneLen = runLeft + 1.5f;
        laneHalfW = (prof.HitReach > 0.5f ? prof.HitReach : 1.5f) + 0.6f;
        leftSec = b.phase == ChargePhase.Anticipation ? math.max(0f, prof.Anticipation - el) : 0f;
        return true;
    }

    // The view of one charger for this character (null if not a tracked charger).
    public static ChargeView View(Entity brute, Entity player, out int chargeN)
    {
        chargeN = 0;
        if (!_brutes.TryGetValue(brute, out var b)) return null;
        chargeN = b.chargeN;
        float el = Seconds(_tick - b.phaseTick);
        var v = new ChargeView { phase = b.phase, phaseElapsed = el, pos = new V2(b.pos.x, b.pos.z) };
        var d = b.dir.xz; if (math.lengthsq(d) > 1e-6f) { d = math.normalize(d); v.dir = new V2(d.x, d.y); }
        v.targetKnown = b.target != Entity.Null;
        v.aimAtMe = b.target == player && (b.phase == ChargePhase.Anticipation || b.phase == ChargePhase.Charging);
        v.capKnown = b.maxDmg >= 0; v.capOff = b.maxDmg == 0;
        v.targetsOther = b.curTargetPlayer && b.curTarget != player;   // review-2d1a-3 확인 2: it aims at the host or a mate   // 2d-1a (design-2d.md H3): the strike gate is what the game itself reads
        var prof = b.profile ?? CommitProfile.Brute;
        float vulnDur = VulnDuration(prof);
        if (b.phase == ChargePhase.Vulnerable) v.vulnLeft = math.max(0f, vulnDur - Seconds(_tick - b.connectTick));
        if (b.phase == ChargePhase.Recover) v.recoverLeft = math.max(0f, 1.6f - el);
        if (b.phase == ChargePhase.Ready) v.cooldownLeft = b.exited ? math.max(0f, prof.CooldownAfter - Seconds(_tick - b.exitTick)) : (b.cdRunning ? math.max(0f, b.cdLeft) : -1f);
        return v;
    }

    // A choice applied during a charge aimed at this player (for the CHARGE end line).
    public static void NotePick(Entity player, int req, string key, string pred, float now)
    {
        foreach (var b in _brutes.Values)
            if (b.antStart >= 0f && b.target == player && b.phase != ChargePhase.Ready)
                b.picks.Add($"#{req} {key} pred={pred} @+{now - b.antStart:F2}s phase={b.phase}");
    }

    // First movement of the dodge during a charge aimed at this player.
    public static void NoteMove(Entity player, float now)
    {
        foreach (var b in _brutes.Values)
            if (b.antStart >= 0f && b.target == player && b.firstMove < 0f && (b.phase == ChargePhase.Anticipation || b.phase == ChargePhase.Charging))
                b.firstMove = now;
    }
}
