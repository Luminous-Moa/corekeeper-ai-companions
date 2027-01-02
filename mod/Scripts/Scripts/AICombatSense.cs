// AICombatSense — 전투 스크립트 1a · 1b-1: what the combat script reads every frame (design 2.2).
//  - enemies within CombatScriptParams.SenseTiles: position, health, and for a kind with a melee attack its attack state
//    every frame (StateInfoCD compared by StateID, MeleeAttackStateCD's inner state / timer / hitDone, the cooldown timer),
//    when its last wind-up ended; whether it targets me and whether a wall is between us every 0.2 s
//  - per enemy kind, once: every attack component it has, the melee numbers and the hit shape from its prefab properties
//    (with the shape's extra offset, the axis-aim flag and the pushback), its melee damage field, the game facts' record
//    (which attack kinds the data knows — the safety valve reads this), and the longest lunge seen of the kind
//  - me: health (and whether a drop is a hit), position, my combat radius; the server's tick; the game's own damage record
//    of each enemy on me (PlayerRecentAttackersBuffer — a hit shows there also when my health does not drop)
//  - the clock: NetworkTime.ElapsedNetworkTime — the time the game's attack timers run on (inside the simulation group the
//    server world's time is that value; out here, in the mod's Update, World.Time is the frame clock, which runs ahead of it).
//    The field is internal, so it is read by reflection (measured: it reads, offset 0.09~0.18 s, no drift against the ticks).
//    If it cannot be read the frame clock is used and the cost line says clock=FRAME.
//  - the events of the frame (an enemy came or went, one began or stopped targeting me, the line to one opened or closed,
//    I was hit): the brain hook makes its heavy observation only then (design 2.2)
//  - the walk map (Core/AICombatGround.cs), read only when a walking body asks (Ground)
// The reads go into the measure (Core/AICombatMeasure.cs), whose lines are logged here as COMBAT-MEASURE.
// The state is per member id (not in the skill): the brain hook reads it while a door-closing tail keeps the skill's Tick
// from running (review 2, 2.1-7).
// Runs from AIBrain.CombatScriptTick and CombatScriptSkill.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Pug.UnityExtensions;
using Pug.Properties;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AICombatSense
{
    // prefab property keys of the melee attack (game code MeleeAttackStateSystem)
    private const int MeleeRange = 645227842, MeleeAnticipation = -1905185935, MeleeHitAt = 545957351;
    private const int MeleeAttackLen = 1367151486;    // the attack phase's length (decompiled :233)
    private const int MeleeLungeSpeed = 1170370443;   // the speed set at the wind-up's end (decompiled :235, :246-256)
    private const int HitCentre = -1904742027, HitRadius = 357566566, HitBoxA = 1153104871, HitBoxB = -1811254130;   // Hit(): offset along the aim, radius, box half widths
    private const int HitOffset = 1999023340, HitPushback = 365293100, AimToAxis = 1014900390;                       // Hit(): an extra offset (float3), the pushback; the aim snapped to an axis (decompiled :212, :837, :841)
    private const int NoAimInWindup = -1825197047, AimFixedInAttack = 848748550, AlwaysLunges = -1515951795;          // flags (decompiled :208-211, :234)

    public sealed class KindInfo
    {
        public ObjectID Id; public bool Known, Melee, Jump, Range, Beam, Mortar, Charge, Touch, Boss;
        public float Reach = -1f, Anticipation = -1f, HitAt = -1f, AttackLen = -1f, Centre = -1f, Radius = -1f, BoxA = -1f, BoxB = -1f, LungeSpeed = -1f, Pushback = -1f;
        public float3 Offset; public bool HasOffset;
        public bool NoAimWindup, AimFixed, LungeAlways, AxisAim;
        public int MeleeDamage = -1;
        public int DataDamage = -1;       // 2a-1: the game facts' melee damage (normal difficulty), the reckoning's second source
        public GameFactsHit Facts = GameFactsHit.None; public string OtherAttacks = "";   // the game facts' record of the kind
        public float CooldownMin = -1f, CooldownMax = -1f, Chase = -1f;   // … (normal difficulty), -1 when it has none
        public float ChaseGiveUpMax = -1f; public bool ChaseNeverGivesUp;   // its chase gives up after at most this (s; -1 not in the record), or never
        public float LungeMax;            // the longest lunge seen of this kind since the game started (tiles; 0 none yet)
        // P1a (전투 전종 설계 3.5.1-2 ③): the kind's largest record damage of melee / jump / range / charge / mortar (normal
        // difficulty; 0 none) and its attack kind; the level of the first entity read (-1 not read; the kind line's level=)
        public int OneHitData; public string OneHitKind = ""; public int Level0 = -1;
        public JumpProfile JumpP;          // P2 (3.3 J): the jump attack's numbers (the record over the measured defaults); null: no jump
        public CommitProfile CommitP;      // per-kind charge profile from game facts; null: no charge attack
        public float RangeMax;             // TPC 실기 결함 1: its ranged reach from the record (0 none)
        public RangeProfile RangeP;        // R 몸 (설계 3.3 R): the range attack's shot from the record (null: none)
        public bool BurnShot;              // its shot burns (AICombatFacts.BurnShotKind)
        public bool IsRanged => Range || Beam || Mortar || RangeMax > 0f;
    }

    public sealed class Foe
    {
        public Entity E; public ObjectID Id; public string Name = ""; public KindInfo Kind;
        public float3 Pos; public int Hp; public float Dist;
        public int Phase; public float PhaseLeft = -1f, CooldownLeft = -1f; public bool HitDone, State0;
        public bool TargetsMe, DirectTargetsMe, TargetsMate, Blocked; public float SlowAt = -99f; public bool SlowRead;
        public bool RangedAttackingMe; public float RangedAttackAt = -999f;
        public float TargetsMeAt = -999f; // realtime it last targeted me (1b-2: it drops and takes up its target many times a fight)
        public float TargetsMateAt = -999f; // realtime it last targeted the host or an ally player
        public float HitMeAt = -999f;     // realtime of its last hit on me (my health dropped on its attack, or the game's damage record named it)
        public float ConfirmedHitMeAt = -999f; // realtime of its last game-confirmed hit on me (damage record or owned projectile)
        public double TellEndAt = double.NaN; public float3 TellEndPos; int _lastPhase;   // the game time its last wind-up ended, and where it stood then
        public long RecTick = -1;         // the tick of the game's latest damage record on me by it
        public bool RecIsShot;            // whether the latest damage record on me came from a projectile owned by this foe
        public float Zone;
        public int SeenFrame;
        public int Level = -1;            // P1a (3.5.1-2 ④): this entity's LevelCD.level (-1 not read), read when it came into the sense
        // P2 (S/AIJumpRead.cs): its jump — the phase, the wind-up's rest (-1 not read), aimed at me, the landing's centre (set on the
        // air's first frame), when the air started / it landed, its jumps seen
        public CombatJumpPhase JumpPhase; public float JumpLeft = -1f; public bool JumpAimMe, JumpHasLand; public float2 JumpLand;
        public float JumpAirAt = -99f, JumpLandAt = -99f; public int JumpN;
        // … the air's / the landing pause's rest (-1 not read), its attack cooldown timer (AttackCooldownTimerCD): read, running, the rest (-1 not running / not read)
        public float JumpStateLeft = -1f; public bool JumpCdRead, JumpCdRunning; public float JumpCdLeft = -1f;
        // R 몸 (S/AIRangeRead.cs): its range attack — the phase, the wind-up's rest (-1 not read), aimed at me, the aim's lock in the wind-up,
        // the entity's state straight, the line of the moment (spawn point, direction); the shots seen (number, when, the shot's line)
        public RangePhase RangePhase; public float RangeLeft = -1f; public bool RangeAimMe, RangeLocked, RangeStraight, RangeRead, RangeHasLine, RangeFinal;   // RangeFinal: 검수 8 B1, the tick before the shot
        public float2 RangeFrom, RangeDir; public int RangeShotsDone;
        public int ShotN; public float ShotAt = -99f, ShotAge; public float2 ShotFrom, ShotDir; public bool ShotHasLine, ShotAimMe;
        // … its attack cooldown timer (AttackCooldownTimerCD): read, running, the rest (-1 not running / not read)
        public bool RangeCdRead, RangeCdRunning; public float RangeCdLeft = -1f;
        internal int LastPhase { get => _lastPhase; set => _lastPhase = value; }
        internal int PrevPhase; internal bool TellStarts;   // the phase of the last frame; a wind-up starts this frame
    }

    public sealed class Reads
    {
        public readonly List<Foe> Foes = new List<Foe>();
        public readonly Dictionary<Entity, Foe> By = new Dictionary<Entity, Foe>();
        public int Frame = -1; public float Now; public double T; public long Tick; public float TickRate;
        public float3 Me; public int Hp = -1, PrevHp = -1, PrevMax = 0, Drop; public bool HurtNow; public float BodyRadiusRead, BodyRadius; public bool BodyAssumed;   // PrevMax: 검수 중-B, the max with conditions of the last read (0 none)
        public float ProjHitLagSec;
        public float LastHurtAt = -999f;
        public int TestHpTo = -1, TestHpFrame = -1;   // 2b 실기 낮-4: the test command 'hp' set this health on this frame (NoteTestHp)
        // P2 (3.8, R2-I5): my walk multiplier from my slow conditions (read every BuffReadSeconds), what it was made of
        public float MySlow = 1f, MySlowAt = -99f, MySlowCell = 1f; public string MySlowText = "";
        public int DotSeen;               // largest burn seen in current fight (value × ticks) for one-hit estimation
        public int DotNow;                // currently active burning remaining damage (0 when no burn is active)
        public int DotPerTick;            // live per-tick burn damage sum for short-window checks
        public bool DotUncertain;         // true when the latest burn condition read failed
        public int ActiveDotTick;         // largest active DoT condition value read on a hurt frame (0 none)
        public float FirstFoeAt = -1f;    // realtime an enemy was first within the sense range (since none was)
        public string Event = "";         // what changed this frame ("" nothing): the hook's heavy observation runs on it
        public CombatMeasure Measure = new CombatMeasure();
        internal readonly CombatShotOwners ShotOwners = new CombatShotOwners();   // the shooter of a damage record that names its projectile
        internal readonly List<(long tick, long attacker, long ownerNow)> ShotSlots = new List<(long, long, long)>();
        internal readonly ShotTrail Trail = new ShotTrail();   // the enemies' projectiles in view (fed by the shots' dodge), for the lines of a hit
        public readonly CombatCost SenseCost = new CombatCost(), StepCost = new CombatCost(), ObserveCost = new CombatCost(), GroundCost = new CombatCost();
        public readonly CombatClock Clock = new CombatClock();
        public readonly CombatGround Ground = new CombatGround(CombatScriptParams.Default.GroundHalf);
        public float CostLineAt = -1f; public long CostLineCalls;
        internal readonly List<CombatFoeSample> Samples = new List<CombatFoeSample>();
        internal readonly List<Entity> Gone = new List<Entity>();

        public Foe Nearest(Predicate<Foe> ok = null)
        {
            Foe best = null;
            foreach (var f in Foes) if ((ok == null || ok(f)) && (best == null || f.Dist < best.Dist)) best = f;
            return best;
        }
        internal void AddEvent(string what) { if (Event.Length < 120) Event = Event == "" ? what : Event + "+" + what; }
    }

    private static readonly Dictionary<string, Reads> _states = new Dictionary<string, Reads>(StringComparer.Ordinal);
    private static readonly Dictionary<(ObjectID id, int variation), KindInfo> _kinds = new Dictionary<(ObjectID, int), KindInfo>();
    // P1a (3.5.1-2 ⑤): the known kinds seen in the sense — their ③ value and when (any member's sense: the kinds of this area)
    private static readonly Dictionary<ObjectID, (int v, float at)> _near = new Dictionary<ObjectID, (int, float)>();
    public static int NearData(float now, CombatScriptParams P)
    {
        int best = 0;
        foreach (var kv in _near) if (now - kv.Value.at <= P.NearDataSeconds && kv.Value.v > best) best = kv.Value.v;
        return best;
    }
    // a kind whose read threw: not kept for good — read again after KindRetrySeconds (구현 검수 1b-1 B7)
    private static readonly Dictionary<(ObjectID id, int variation), (KindInfo k, float at)> _kindFailed = new Dictionary<(ObjectID, int), (KindInfo, float)>();
    private const float KindRetrySeconds = 5f;
    private static float _groundErrAt = -99f;
    private static EntityQuery _foeQ, _timeQ, _critterQ; private static World _qWorld;
    private static System.Reflection.FieldInfo _netField; private static bool _netTried;

    // NetworkTime.ElapsedNetworkTime (internal): NaN when it cannot be read
    private static double NetTime(Unity.NetCode.NetworkTime nt)
    {
        if (!_netTried)
        {
            _netTried = true;
            try { _netField = typeof(Unity.NetCode.NetworkTime).GetField("ElapsedNetworkTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public); } catch { _netField = null; }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT clock: NetworkTime.ElapsedNetworkTime {(_netField != null && _netField.FieldType == typeof(double) ? "found (the game's timer clock is read)" : "NOT found — the frame clock is used; timer rests and hit delays are biased")}");
            if (_netField != null && _netField.FieldType != typeof(double)) _netField = null;
        }
        if (_netField == null) return double.NaN;
        try { return (double)_netField.GetValue(nt); } catch { return double.NaN; }
    }

    public static Reads Cur
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_states.TryGetValue(id, out var s)) _states[id] = s = new Reads();
            return s;
        }
    }

    // 2b 실기 낮-4: TEST ONLY — the command 'hp' (AIBody.Commands.cs) set the current member's health to `hp` now: the next
    // read (검수 낮-5: the first after it, AICombatDecide.TestHpFirstRead) does not take a drop to that value as a hit (hitValues, the hurt event)
    public static void NoteTestHp(int hp) { var s = Cur; s.TestHpTo = hp; s.TestHpFrame = Time.frameCount; }

    private static void Queries(World server)
    {
        if (_qWorld == server && server.IsCreated) return;
        var em = server.EntityManager;
        _foeQ = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>());
        _timeQ = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>());
        _critterQ = em.CreateEntityQuery(ComponentType.ReadOnly<CritterCD>(), ComponentType.ReadOnly<LocalTransform>());
        _qWorld = server;
    }

    // Shares the cached hostile-enemy query with arena-wide boss readers without creating duplicate ECS queries.
    internal static EntityQuery EnsureFoeQuery(World server)
    {
        Queries(server);
        return _foeQ;
    }

    internal static float Left(ThreadSafeTimerSimple t, double now)
    {
        if (!t.isRunning) return -1f;
        try { return math.max(0f, t.GetRemainingTime(now)); } catch { return -1f; }
    }

    internal static bool IsBossEntity(EntityManager em, Entity e, ObjectID id)
    {
        if (AICombatBoss.IsSupported((int)id)) return true;
        if (e != Entity.Null && em.Exists(e) && em.HasComponent<BossCD>(e)) return true;
        return id != ObjectID.None && AICombatHandoff.IsBossName(id.ToString());
    }

    // Single check for a non-boss enemy standing inside the main base.
    internal static bool IsNonBossInBase(EntityManager em, Entity e, ObjectID id, float3 pos)
        => AIWayLayer.Memory.InBase(pos.x, pos.z) && !IsBossEntity(em, e, id);

    // What an enemy kind attacks with and its melee numbers, read once per (id, variation) from an entity of it.
    public static KindInfo KindOf(EntityManager em, Entity e, ObjectID id)
    {
        int variation = 0;
        try { if (e != Entity.Null && em.Exists(e) && em.HasComponent<ObjectDataCD>(e)) variation = em.GetComponentData<ObjectDataCD>(e).variation; } catch { }
        var key = (id, variation);
        if (_kinds.TryGetValue(key, out var k)) return k;
        float nowK = Time.realtimeSinceStartup;
        if (_kindFailed.TryGetValue(key, out var bad) && nowK - bad.at < KindRetrySeconds) return bad.k;
        k = new KindInfo { Id = id };
        string facts = "data: not read";
        try
        {
            bool hasPr = em.HasComponent<ObjectPropertiesCD>(e);
            var pr = hasPr ? em.GetComponentData<ObjectPropertiesCD>(e) : default;
            k.Melee = em.HasComponent<MeleeAttackStateCD>(e); k.Jump = em.HasComponent<JumpAttackStateCD>(e);
            k.Range = em.HasComponent<RangeAttackStateCD>(e); k.Beam = em.HasComponent<BeamAttackStateCD>(e); k.Mortar = em.HasComponent<ShootMortarProjectileStateCD>(e);
            k.Charge = em.HasComponent<ChargeAttackStateCD>(e);
            k.Touch = em.HasComponent<TouchAttackCD>(e);
            if (k.Melee)
            {
                k.MeleeDamage = em.GetComponentData<MeleeAttackStateCD>(e).meleeDamage;
                if (hasPr)
                {
                    if (pr.TryGet<float>(MeleeRange, out float r)) k.Reach = r;
                    if (pr.TryGet<float>(MeleeAnticipation, out float a)) k.Anticipation = a;
                    if (pr.TryGet<float>(MeleeHitAt, out float h)) k.HitAt = h;
                    if (pr.TryGet<float>(MeleeAttackLen, out float l)) k.AttackLen = l;
                    if (pr.TryGet<float>(HitCentre, out float c)) k.Centre = c;
                    if (pr.TryGet<float>(HitRadius, out float rad)) k.Radius = rad;
                    if (pr.TryGet<float>(HitBoxA, out float ba)) k.BoxA = ba;
                    if (pr.TryGet<float>(HitBoxB, out float bb)) k.BoxB = bb;
                    if (pr.TryGet<float>(MeleeLungeSpeed, out float ls)) k.LungeSpeed = ls;
                    if (pr.TryGet<float>(HitPushback, out float pb)) k.Pushback = pb;
                    try { if (pr.TryGet<float3>(HitOffset, out float3 off)) { k.Offset = off; k.HasOffset = true; } } catch { }
                    k.NoAimWindup = pr.Has(NoAimInWindup); k.AimFixed = pr.Has(AimFixedInAttack); k.LungeAlways = pr.Has(AlwaysLunges); k.AxisAim = pr.Has(AimToAxis);
                }
            }
            var hit = AIGameFacts.Monster((int)id, variation, out var gm);
            k.Facts = hit;
            facts = $"data: {hit}";
            if (hit == GameFactsHit.Found && gm != null)
            {
                k.Boss = gm.isBoss == true;
                k.OtherAttacks = AICombatScript.OtherAttacks(gm.attacks.ConvertAll(x => x.kind));
                if (gm.chaseTilesPerSec.HasValue) k.Chase = gm.chaseTilesPerSec.Value;
                if (gm.chaseGiveUpMaxSec.HasValue) k.ChaseGiveUpMax = gm.chaseGiveUpMaxSec.Value;
                k.ChaseNeverGivesUp = gm.chaseNeverGivesUp == true;
                var ma = gm.attacks.Find(x => x.kind == "melee");
                if (ma != null)
                {
                    if (ma.cooldownMin.HasValue) k.CooldownMin = ma.cooldownMin.Value;
                    if (ma.cooldownMax.HasValue) k.CooldownMax = ma.cooldownMax.Value;
                    if (ma.damage.HasValue) k.DataDamage = ma.damage.Value;
                    facts += $" melee tell {N(ma.tell)} active {N(ma.active)} hitAt {N(ma.hitAt)} cooldown {N(ma.cooldownMin)}~{N(ma.cooldownMax)} range {N(ma.rangeMax)} hitRadius {N(ma.hitRadius)} damage {(ma.damage.HasValue ? ma.damage.Value.ToString() : "-")}";
                }
                else if (AICombatCommit.Takes(id.ToString()) || AICombatCommit.PureCharge(k.Charge, k.Melee, k.Jump, k.Range, k.Touch, k.Boss, k.Facts, k.OtherAttacks))
                {
                    // review-2d1a HEAD C1: a pure-charge kind has no melee — its hit on me is reckoned from the record's charge damage through my armour
                    var ca = gm.attacks.Find(x => x.kind == "charge");
                    k.DataDamage = AICombatCommit.ChargeDataDamage(ca != null ? ca.damage : null);
                    facts += $" charge damage {k.DataDamage}";
                }
                k.OneHitData = AICombatFacts.KindOneHit(gm, out k.OneHitKind);   // P1a (3.5.1-2 ③, B3)
                k.RangeMax = AICombatFacts.KindRangeMax(gm); if (k.RangeMax > 0f) facts += $" rangeMax {k.RangeMax:0.#}";   // TPC 실기 결함 1
                k.RangeP = RangeProfile.FromFacts(gm); if (k.RangeP != null) facts += $" rangeProfile [{k.RangeP.Text()}]";   // R 몸 (3.3 R)
                k.BurnShot = AICombatFacts.BurnShotKind(gm); if (k.BurnShot) facts += " burnShot";
                if (k.Jump || gm.attacks.Exists(x => x.kind == "jump")) { k.JumpP = JumpProfile.FromFacts(gm); facts += $" jumpProfile [{k.JumpP.Text()}]"; }   // P2
                if (k.Charge || gm.attacks.Exists(x => x.kind == "charge")) { k.CommitP = CommitProfile.FromFacts(gm); facts += $" commitProfile [{k.CommitP.Text()}]"; }
                facts += $" oneHitData {k.OneHitData}{(k.OneHitKind != "" ? "(" + k.OneHitKind + ")" : "")}";
                facts += $" chase {N(gm.chaseTilesPerSec)} boss {(gm.isBoss == true ? 1 : 0)} attacks [{string.Join(",", gm.attacks.ConvertAll(x => x.kind))}] otherAttacks [{k.OtherAttacks}]";
            }
            if (k.RangeMax <= 0f)
            {
                float ecsRange = 0f;
                if (k.Range)
                {
                    var ra = em.GetComponentData<RangeAttackStateCD>(e);
                    if (ra.maxDistanceFromTargetToAllowAttack > ecsRange) ecsRange = ra.maxDistanceFromTargetToAllowAttack;
                }
                if (k.Beam)
                {
                    var ba = em.GetComponentData<BeamAttackStateCD>(e);
                    if (ba.beamReachDistance > ecsRange) ecsRange = ba.beamReachDistance;
                }
                if (k.Mortar)
                {
                    var ma = em.GetComponentData<ShootMortarProjectileStateCD>(e);
                    if (ma.minMaxDistanceToTargetToShootSqr.y > 0f)
                    {
                        float mr = math.sqrt(ma.minMaxDistanceToTargetToShootSqr.y);
                        if (mr > ecsRange) ecsRange = mr;
                    }
                }
                if (ecsRange > 0f) { k.RangeMax = ecsRange; facts += $" ecsRangeMax {ecsRange:0.#}"; }
            }
            k.Boss = k.Boss || IsBossEntity(em, e, id);
            try { if (em.HasComponent<LevelCD>(e)) k.Level0 = em.GetComponentData<LevelCD>(e).level; } catch { }   // P1a (7절 측정: is the enemy's level read)
            k.Known = true;
        }
        catch (Exception ex)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT kind {id}: read failed ({ex.GetType().Name}: {ex.Message}); read again in {KindRetrySeconds:F0} s (until then the kind is unknown: not taken)");
            k = new KindInfo { Id = id };
            try { k.Boss = IsBossEntity(em, e, id); } catch { k.Boss = id != ObjectID.None && AICombatHandoff.IsBossName(id.ToString()); }
            _kindFailed[key] = (k, nowK);
            return k;
        }
        _kindFailed.Remove(key);
        _kinds[key] = k;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT kind {id}: known={(k.Known ? 1 : 0)} melee={(k.Melee ? 1 : 0)} jump={(k.Jump ? 1 : 0)} range={(k.Range ? 1 : 0)} charge={(k.Charge ? 1 : 0)} touch={(k.Touch ? 1 : 0)} boss={(k.Boss ? 1 : 0)}"
            + $" | game now: reach {k.Reach:F2} anticipation {k.Anticipation:F3} hitAt {k.HitAt:F3} attackLen {k.AttackLen:F3} hitCentre {k.Centre:F2} hitRadius {k.Radius:F2} hitBox {k.BoxA:F2}x{k.BoxB:F2} hitOffset {(k.HasOffset ? $"({k.Offset.x:F2},{k.Offset.y:F2},{k.Offset.z:F2})" : "-")} pushback {k.Pushback:F2} lungeSpeed {k.LungeSpeed:F2} noAimInWindup={(k.NoAimWindup ? 1 : 0)} aimFixedInAttack={(k.AimFixed ? 1 : 0)} aimToAxis={(k.AxisAim ? 1 : 0)} alwaysLunges={(k.LungeAlways ? 1 : 0)} meleeDamage {k.MeleeDamage} (-1 = not read) level={k.Level0}"
            + $" | {facts}" + KindAvoidText(k));
        return k;
    }
    // 2a-1 (design 2.4): whether the kind's melee attack can be dodged while fighting it, with the zone of a lunge not seen yet
    // (speed × 0.1) and my radius assumed — the kind line, once per kind (the engage line has the fight's own numbers)
    private static string KindAvoidText(KindInfo k)
    {
        if (!k.Known || !k.Melee) return "";
        var P = CombatScriptParams.Default;
        float zone = AICombatScript.ZoneRadius(k.Centre, k.Radius, AICombatScript.LungeTiles(0f, k.LungeSpeed, P), k.Reach, P.BodyRadiusFallback, P);
        var a = AICombatFacts.Avoidable(k.Reach, zone, k.Anticipation, k.CooldownMin, P.SwingSeconds, P, out string why);
        return $" | avoid={a} zone {zone:F2} ({why})";
    }
    private static string N(float? v) => v.HasValue ? v.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "-";

    // The safety valve's facts of one threat enemy: its kind, and its own melee switch read now (design 2.7-3).
    public static CombatThreatInfo ThreatOf(EntityManager em, Entity e, ObjectID id)
    {
        var k = KindOf(em, e, id);
        bool off = false;
        try { if (k.Melee && em.HasComponent<MeleeAttackStateCD>(e)) off = em.GetComponentData<MeleeAttackStateCD>(e).isDisabled; } catch { }
        return new CombatThreatInfo { Name = id.ToString(), ObjectId = (int)id, Known = k.Known, Melee = k.Melee, Jump = k.Jump, Range = k.Range, Charge = k.Charge, Touch = k.Touch, Boss = k.Boss, MeleeDisabled = off, Facts = k.Facts, OtherAttacks = k.OtherAttacks,
            CommitKnown = AICombatCommit.Takes(id.ToString()) || AICombatCommit.PureCharge(k.Charge, k.Melee, k.Jump, k.Range, k.Touch, k.Boss, k.Facts, k.OtherAttacks), JumpTell = k.JumpP != null ? k.JumpP.Tell : 0f,
            RangeKnown = k.RangeP != null && k.RangeP.Straight && AIRangeRead.StraightOf(em, e) };
    }

    internal struct TileFireCellReader : AICombatFire.IFireCellReader
    {
        private readonly AITileReader _tr;
        public TileFireCellReader(AITileReader tr) => _tr = tr;
        public FireCell Read(int x, int y)
        {
            _tr.Read(new int2(x, y), out var cl);
            return cl.ShutsLine ? FireCell.Wall : FireCell.Clear;
        }
    }

    // Checks whether any wall tile blocks the straight DDA line between me and enemy (shared with Shoot.cs wall tile set).
    internal static bool Blocked(AITileReader tr, float2 me, float2 enemy)
    {
        int myX = AICombatFire.CellOf(me.x), myY = AICombatFire.CellOf(me.y);
        int eX = AICombatFire.CellOf(enemy.x), eY = AICombatFire.CellOf(enemy.y);
        var reader = new TileFireCellReader(tr);
        return AICombatFire.LineShut(me.x, me.y, enemy.x, enemy.y, myX, myY, eX, eY, ref reader, out _, out _, out _);
    }

    // The read of this frame (once per frame per character; the hook and the skill both ask).
    public static Reads Frame(World server, Entity player, float now) => Frame(server, player, now, false);

    internal static Reads Frame(World server, Entity player, float now, bool suppressDropHeuristic)
    {
        var st = Cur;
        if (st.Frame == Time.frameCount) return st;
        st.Frame = Time.frameCount;
        long t0 = Stopwatch.GetTimestamp();
        try { using (AIFrameProf.S("combat.sense")) Read(server, player, now, st, suppressDropHeuristic); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: sense failed", e); }
        st.SenseCost.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
        foreach (var l in st.Measure.Lines) AIPlayerSpikeMod.Log("COMBAT-MEASURE " + l);
        st.Measure.Lines.Clear();
        if (st.Foes.Count > 0 && now - st.CostLineAt >= 30f) CostLine(st, now, "30s");
        return st;
    }

    public static void CostLine(Reads st, float now, string why)
    {
        if (st.SenseCost.Calls == st.CostLineCalls) return;
        st.CostLineAt = now; st.CostLineCalls = st.SenseCost.Calls;
        // per frame the script costs sense + step; the observation is one more read at an event (at most once a second
        // otherwise) while it holds or waits for a fight; the walk map is read while a body walks (0.25 s or a new tile)
        AIPlayerSpikeMod.Log($"COMBAT-MEASURE cost ({why}; since this fight's start) {st.SenseCost.Text("sense(the per-frame read)")} | {st.StepCost.Text("step(the skill's Tick without the read and the walk map)")} | {st.ObserveCost.Text("observe(the hook's heavy threat reading)")} | {st.GroundCost.Text("ground(the walk map's read)")} | {st.Clock.Text()}");
    }
    public static void SummaryLine(Reads st, string why)
    {
        AIPlayerSpikeMod.Log($"COMBAT-MEASURE ({why}) {st.Measure.Summary()}");
        foreach (var l in st.Measure.KindLines()) AIPlayerSpikeMod.Log("COMBAT-MEASURE " + l);   // 2a-1: per kind since the game started (lunge, hit delay)
    }
    // A new fight (or a new measure line): the summary and the cost are of that stretch only (구현 검수 A2 · A5).
    public static void NewStretch(Reads st, float now)
    {
        st.Measure.ResetSamples();
        st.SenseCost.Reset(); st.StepCost.Reset(); st.ObserveCost.Reset(); st.GroundCost.Reset();
        st.CostLineAt = now; st.CostLineCalls = 0;
    }

    private static void Read(World server, Entity player, float now, Reads st, bool suppressDropHeuristic = false)
    {
        var em = server.EntityManager;
        var P = CombatScriptParams.Default;
        st.Event = "";
        if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return;
        Queries(server);
        st.Now = now;
        st.TickRate = AIMotion.TickRate(server); st.Tick = 0;
        double net = double.NaN;
        try
        {
            if (_timeQ.CalculateEntityCount() == 1)
            {
                var nt = _timeQ.GetSingleton<Unity.NetCode.NetworkTime>();
                if (nt.ServerTick.IsValid) st.Tick = nt.ServerTick.TickIndexForValidTick;
                net = NetTime(nt);
            }
        }
        catch { }
        // the game's timer clock (CombatClock); the step is the game's own float 1 / rate
        st.T = st.Clock.Pick(net, server.Time.ElapsedTime, st.Tick, st.TickRate > 0f ? (double)(1f / st.TickRate) : 0.0);
        st.Me = em.GetComponentData<LocalTransform>(player).Position;
        st.BodyRadiusRead = em.HasComponent<CombatRadiusCD>(player) ? em.GetComponentData<CombatRadiusCD>(player).radius : 0f;
        st.BodyRadius = AICombatScript.BodyRadius(st.BodyRadiusRead, P, out st.BodyAssumed);
        bool hasInterpDelay = em.HasComponent<ClientInput>(player);
        byte interpDelay = hasInterpDelay ? em.GetComponentData<ClientInput>(player).deterministicInterpolationDelay : (byte)0;
        st.ProjHitLagSec = AICombatRange.ProjectileHitLagSeconds(hasInterpDelay, interpDelay, st.TickRate, P.VictimHitDelay);
        int hp = 1, maxNow = 0;
        if (em.HasComponent<HealthCD>(player))
        {
            var hc = em.GetComponentData<HealthCD>(player); hp = hc.health;
            try { maxNow = AIExperience.MaxHp(em, player, hc); } catch { maxNow = 0; }   // 2b 실기 낮-4: the max with conditions of THIS frame
        }
        // a lower max health (hunger; 2b 실기 낮-4: a max health buff that ended — AIVitals' max is of its last tick) is no hit,
        // nor the test command 'hp' (it set this very value a frame or two ago); Drop is the hit's own part (Core AICombatDecide.HitDrop)
        // 검수 낮-5: the command's mark holds until the first read after it (Core AICombatDecide.TestHpFirstRead), not 3 frames
        int testAge = AICombatDecide.TestHpFirstRead(ref st.TestHpTo, ref st.TestHpFrame, out int testTo);
        // 검수 중-B: with the last read's max — a changed max scaled the health first (the game's UpdateHealthByMaxHealthSystem)
        st.Drop = AICombatDecide.HitDrop(st.PrevHp, hp, maxNow, AIVitals.LostSince(st.PrevHp, hp), testTo, testAge, st.PrevMax);
        st.HurtNow = st.Drop > 0;
        bool environmental = st.HurtNow && AIVitals.EnvironmentalDrop(server, player, st.Me, now, hp, st.Drop);
        st.ActiveDotTick = st.HurtNow ? AIVitals.MaxActiveDotValue(em, player) : 0;
        st.PrevHp = hp; st.Hp = hp; st.PrevMax = maxNow;
        if (st.HurtNow) { st.LastHurtAt = now; st.AddEvent("hurt"); }
        st.Measure.HitDelay = P.VictimHitDelay; st.Measure.MinHitDrop = P.MinHitDrop;
        if (now - st.MySlowAt >= P.BuffReadSeconds) { MySlowRead(em, player, now, st); BurnRead(server, player, st); }   // P2 (R2-I5); ace247e3 결함 1

        // the game's own damage record on me: the latest tick per attacker
        DynamicBuffer<PlayerRecentAttackersBuffer> rec = default; bool hasRec = false;
        try { if (em.HasBuffer<PlayerRecentAttackersBuffer>(player)) { rec = em.GetBuffer<PlayerRecentAttackersBuffer>(player, true); hasRec = true; } } catch { hasRec = false; }
        if (hasRec) ShotOwnersRead(em, rec, st);

        int frame = st.Frame;
        AITileReader tiles = null;   // made once per read, only when an enemy's slow reads are due
        using (var ents = _foeQ.ToEntityArray(Allocator.Temp))
        using (var trs = _foeQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        {
            bool fleeingRanged = AIBrain.CombatScriptIsFleeing();
            for (int i = 0; i < ents.Length; i++)
            {
                float d = math.distance(trs[i].Position.xz, st.Me.xz);
                bool bossInRange = em.HasComponent<BossCD>(ents[i])
                    && AICombatBossRead.IsBossInSenseRange(em, ents[i],
                        em.HasComponent<ObjectDataCD>(ents[i]) ? em.GetComponentData<ObjectDataCD>(ents[i]).objectID : ObjectID.None,
                        st.Me, trs[i].Position, d);
                // ace247e3 실기 결함 2 (held #5: escaped by the aggro end 15.8 tiles from the take, shot from 12 tiles a second later — the
                // Shaman was past the sense's 12 tiles, so RangedNear could not see it): a ranged kind is read to RangedSenseTiles
                bool keepCommitPursuit = d <= P.RangedSenseTiles && AIBrain.CombatScriptIsHeldCommit(ents[i], player, d, now);
                bool keepRangedFlight = fleeingRanged && d <= P.RangedFlightSenseMaxTiles && AIBrain.CombatScriptIsTrackedRangedFlightFoe(ents[i], d, now);
                if (!keepCommitPursuit && !keepRangedFlight)
                    if (d > P.SenseTiles && !(d <= P.RangedSenseTiles && RangedKindAt(em, ents[i])) && !bossInRange && !AIBrain.CombatScriptIsGuarding(ents[i]) && !(d <= P.RangedSenseTiles && AIBrain.CombatScriptIsBaseFoe(ents[i]))) continue;
                var e = ents[i];
                if (!AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                int ehp = em.GetComponentData<HealthCD>(e).health;
                if (ehp <= 0) continue;
                bool newlyAdded = false;
                if (!st.By.TryGetValue(e, out var f))
                {
                    var id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                    f = new Foe { E = e, Id = id, Name = id.ToString(), Kind = KindOf(em, e, id) };
                    try { if (em.HasComponent<LevelCD>(e)) f.Level = em.GetComponentData<LevelCD>(e).level; } catch { }   // P1a (3.5.1-2 ④)
                    st.By[e] = f; st.Foes.Add(f);
                    newlyAdded = true;
                    if (st.FirstFoeAt < 0f) st.FirstFoeAt = now;
                    st.AddEvent("new:" + id);
                }
                f.SeenFrame = frame; f.Pos = trs[i].Position; f.Hp = ehp; f.Dist = d;
                f.Phase = 0; f.PhaseLeft = -1f; f.HitDone = false; f.CooldownLeft = -1f; f.State0 = false;
                if (!f.Kind.Known) f.Kind = KindOf(em, e, f.Id);   // a failed kind read is tried again (KindOf holds it back for KindRetrySeconds)
                var k = f.Kind;
                if (k.Known && k.Melee && em.HasComponent<StateInfoCD>(e))
                {
                    var cur = em.GetComponentData<StateInfoCD>(e).currentState;
                    if (cur == StateID.MeleeAttack || cur == StateID.MeleeAttackContinuous)
                    {
                        var m = em.GetComponentData<MeleeAttackStateCD>(e);
                        f.Phase = m.internalState == MeleeAttackStateCD.InternalState.Hitting ? 2 : 1;
                        // inner state 0: the state was entered this tick and its wind-up timer starts on the next one
                        f.PhaseLeft = m.internalTimer.isRunning ? Left(m.internalTimer, st.T) : m.internalState == 0 ? k.Anticipation : -1f;
                        f.HitDone = m.hitDone; f.State0 = f.Phase == 1 && m.internalState == 0 && !m.internalTimer.isRunning;
                    }
                    else if (em.HasComponent<AttackCooldownTimerCD>(e))
                    {
                        var cd = em.GetComponentData<AttackCooldownTimerCD>(e).Value;
                        f.CooldownLeft = cd.isRunning ? Left(cd, st.T) : 0f;   // melee: a timer that is not running = ready
                    }
                }
                // the wind-up's end as a time (design 2.3: "the hit is over" is a time after it), and the lunge from where it stood then
                if (f.Phase == 2 && f.LastPhase != 2)
                {
                    f.TellEndAt = k.AttackLen > 0f && f.PhaseLeft >= 0f ? st.T + f.PhaseLeft - k.AttackLen : st.T;
                    f.TellEndPos = f.Pos;
                }
                if (f.Phase == 2) { float lunge = math.distance(f.Pos.xz, f.TellEndPos.xz); if (lunge > k.LungeMax && lunge < 6f) k.LungeMax = lunge; }
                f.LastPhase = f.Phase;
                bool was = f.TargetsMe, wasRanged = f.RangedAttackingMe;
                bool hasTarget = false;
                Entity tgt = Entity.Null;
                StateID curState = StateID.Idle;
                try { hasTarget = AIEdge.TryReadTarget(em, e, out tgt, out curState); } catch { }
                bool readTarget = hasTarget && tgt == player;
                f.DirectTargetsMe = readTarget;
                f.TargetsMe = readTarget;
                f.TargetsMate = hasTarget && tgt != Entity.Null && tgt != player && em.Exists(tgt) && em.HasComponent<PlayerGhost>(tgt);
                if (f.TargetsMate) f.TargetsMateAt = now;
                if (AICombatScript.HitTargetsMe(f.TargetsMe, f.HitMeAt > -900f ? now - f.HitMeAt : -1f, P)) f.TargetsMe = true;
                f.RangedAttackingMe = readTarget && AIEdge.IsRangedAttackState(em, e, curState);
                if (f.RangedAttackingMe) f.RangedAttackAt = now;
                else if (hasTarget && tgt != player) f.RangedAttackAt = -999f;
                if (was != f.TargetsMe) st.AddEvent(f.TargetsMe ? "targetsMe" : "targetsMeOff");
                bool needBlocked = now - f.SlowAt >= 0.2f || (!was && f.TargetsMe) || (!wasRanged && f.RangedAttackingMe);
                if (needBlocked)
                {
                    f.SlowAt = now;
                    bool wasBlocked = f.Blocked;
                    try { if (tiles == null) tiles = new AITileReader(server); f.Blocked = Blocked(tiles, st.Me.xz, f.Pos.xz); } catch { }
                    if (f.SlowRead && wasBlocked != f.Blocked) st.AddEvent(f.Blocked ? "blocked" : "unblocked");
                    f.SlowRead = true;
                }
                if (hasRec)
                {
                    long latest = -1;
                    bool latestShot = false;
                    long ke = EntityKey(e);
                    for (int r = 0; r < rec.Length; r++)
                    {
                        if (!rec[r].Tick.IsValid) continue;
                        long tick = rec[r].Tick.TickIndexForValidTick;
                        if (tick <= latest) continue;
                        long att = EntityKey(rec[r].attacker);
                        if (!st.ShotOwners.Names(tick, att, ke)) continue;
                        latest = tick;
                        latestShot = st.ShotOwners.Owner(tick, att) == ke;
                    }
                    f.RecTick = latest;
                    f.RecIsShot = latestShot;
                    if (newlyAdded && st.Drop > 0 && !environmental && latest >= 0 && st.Tick > 0 && st.Tick >= latest)
                    {
                        float ageSec = st.TickRate > 0f ? (st.Tick - latest) / st.TickRate : (st.Tick - latest) / 20f;
                        if (ageSec <= AIBaseGuard.HurtSeconds)
                            f.ConfirmedHitMeAt = now - ageSec;
                    }
                }
                else f.RecIsShot = false;
                if (f.TargetsMe) f.TargetsMeAt = now;
                f.Zone = AICombatScript.ZoneRadius(k.Centre, k.Radius, AICombatScript.LungeTiles(k.LungeMax, k.LungeSpeed, P), k.Reach, st.BodyRadius, P);
                f.TellStarts = f.Phase == 1 && f.PrevPhase != 1; f.PrevPhase = f.Phase;
                if (k.Known && k.Facts == GameFactsHit.Found) { int kd = Math.Max(k.MeleeDamage, k.OneHitData); if (kd > 0) _near[f.Id] = (kd, now); }   // P1a ⑤
                if (k.Known && k.Jump) { try { AIJumpRead.Read(em, e, player, st.Me, st.T, now, f); } catch { } }   // P2 (3.4)
                if (k.Known && k.Range) { try { AIRangeRead.Read(em, e, player, f.Pos, st.T, now, f, st.TickRate > 0f ? 1f / st.TickRate : 0f); } catch { } }   // R 몸 (3.4 '원거리')
            }
        }
        st.Gone.Clear();
        foreach (var f in st.Foes) if (f.SeenFrame != frame) st.Gone.Add(f.E);
        if (st.Gone.Count > 0) { foreach (var e in st.Gone) st.By.Remove(e); st.Foes.RemoveAll(f => f.SeenFrame != frame); st.AddEvent("gone"); }
        if (st.Foes.Count == 0) st.FirstFoeAt = -1f;

        // the measure: every enemy read — a melee kind's wind-up is followed (its Phase; 0 for every other kind), any enemy's damage
        // record on me counts its hit (LastHitFoe → HitMeAt, the seen hit)
        st.Samples.Clear();
        foreach (var f in st.Foes)
        {
            st.Samples.Add(new CombatFoeSample { Id = f.E.Index, Name = f.Name, Phase = f.Phase, PhaseLeft = f.PhaseLeft, Anticipation = f.Kind.Anticipation, AttackLen = f.Kind.AttackLen, HitDone = f.HitDone, State0 = f.State0, X = f.Pos.x, Y = f.Pos.z, Zone = f.Zone, ZoneOf = f.TellStarts ? ZoneOf(f, st) : null, RecTick = f.RecTick });   // the zone's text only on the frame its tell line is made
        }
        st.Measure.Frame(new CombatMeSample { T = st.T, Tick = st.Tick, TickRate = st.TickRate, Hp = hp, HpIsHit = st.HurtNow && !suppressDropHeuristic, EnvironmentalDrop = environmental, X = st.Me.x, Y = st.Me.z, DotTick = st.ActiveDotTick }, st.Samples);
        if (st.Drop > 0 && st.Measure.FrameRecHits.Count > 0)
        {
            for (int ri = 0; ri < st.Measure.FrameRecHits.Count; ri++)
            {
                int hitId = st.Measure.FrameRecHits[ri].foeId;
                foreach (var f in st.Foes)
                    if (f.E.Index == hitId) f.ConfirmedHitMeAt = now;
            }
        }
        if (st.Measure.LastHitFoe >= 0)
        {
            foreach (var f in st.Foes) if (f.E.Index == st.Measure.LastHitFoe) { f.HitMeAt = now; AIApproachRules.CheckStuckPassHitRelease(f.E, now); }
            if (!st.HurtNow) { st.LastHurtAt = now; st.AddEvent("hitrec"); }   // a recorded hit my health did not show
        }
        try { AICombatExperience.ObserveCombatSense(em, player, st); } catch { }
    }

    // an entity as a number for CombatShotOwners (index and version; 0 none)
    internal static long EntityKey(Entity e) => e == Entity.Null ? 0L : ((long)e.Index << 32) | (uint)e.Version;
    // the damage record's slots of this frame with the owner of a projectile among them (ProjectileCD + OwnerReferenceCD, as the damage
    // probe's AICombat.AttackerOf reads it): the slot of a shot counts for the enemy that shot it
    private static void ShotOwnersRead(EntityManager em, DynamicBuffer<PlayerRecentAttackersBuffer> rec, Reads st)
    {
        st.ShotSlots.Clear();
        for (int r = 0; r < rec.Length; r++)
        {
            if (!rec[r].Tick.IsValid) continue;
            var a = rec[r].attacker; long owner = 0;
            try
            {
                if (a != Entity.Null && em.Exists(a) && em.HasComponent<ProjectileCD>(a) && em.HasComponent<OwnerReferenceCD>(a))
                {
                    var o = em.GetComponentData<OwnerReferenceCD>(a).owner;
                    if (o != Entity.Null && o != a && em.Exists(o)) owner = EntityKey(o);
                }
            }
            catch { owner = 0; }
            st.ShotSlots.Add((rec[r].Tick.TickIndexForValidTick, EntityKey(a), owner));
        }
        st.ShotOwners.Frame(st.ShotSlots);
    }

    // the projectile of this enemy that its latest damage record on me names (0: it names the enemy, or none)
    internal static long ShotOf(Reads st, Foe f)
    {
        long foe = EntityKey(f.E);
        foreach (var s in st.ShotSlots) if (s.tick == f.RecTick && st.ShotOwners.Owner(s.tick, s.attacker) == foe) return s.attacker;
        return 0L;
    }

    private static readonly List<TileCD> _groundLayersScratch = new List<TileCD>(8);

    internal static bool IsSlowTop(TileCD top)
        => top.tileType == PugTilemap.TileType.groundSlime || top.tileType == PugTilemap.TileType.water && top.tileset != 3;

    // Returns whether the top tile at t slows movement (slime floor or shallow water).
    public static bool SlowCell(AITileReader tr, int2 t)
    {
        try { return IsSlowTop(tr.Top(t)); }
        catch { return false; }
    }

    // P2 (R2-I5): my slow conditions (SlowedBySlime, the hunger and mold slows; ApplySlowedBySlime) as one walk multiplier —
    // every condition on me, timed or not (a slime floor's slow may have no end tick while I stand on it); one line when it changes
    // ace247e3 실기 결함 2: whether this entity is of a ranged kind (its kind read once: a range component or a range / mortar record)
    private static bool RangedKindAt(EntityManager em, Entity e)
    {
        try
        {
            var id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
            if (id == ObjectID.None) return false;
            var k = KindOf(em, e, id);
            return k.Known && k.IsRanged;
        }
        catch { return false; }
    }

    // Immediately refreshes active burn DoT before a post-hit eat decision.
    public static void RefreshBurnNow(World server, Entity player, Reads st)
    {
        if (st == null) return;
        BurnRead(server, player, st);
    }

    // ace247e3 실기 결함 1: a burn on me (Burning, condition 16 — its value is the damage of a tick) × the ticks its time left gives: the
    // largest seen is the one hit's damage over time when it is above the measured default (AICombatFacts.Taken)
    private static void BurnRead(World server, Entity player, Reads st)
    {
        // 1378e7fe 실기 결함 2 (no 'dot seen' line with six burns): 16 is Burning's ConditionEffect index (피해-계산 R20 'Burning[16]'), its
        // ConditionID is 29 (AIGameFacts conditions / AIGearKgData) — and a burn on me may be no timed condition of RunningConditions.
        // Read now as the damage probe does (DMGPROBE 'dot:Burning(condition)', AIVitals.HurtWhy): every ConditionsBuffer entry, by id
        // 29 or the name Burning; the ticks from its time left when RunningConditions has it, else the default ticks
        int curDot = 0, curPerTick = 0;
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ConditionsBuffer>(player))
            {
                st.DotNow = 0; st.DotPerTick = 0; st.DotUncertain = false;
                AIVitals.SetBurnDotNow(0);
                return;
            }
            var b = em.GetBuffer<ConditionsBuffer>(player, true);
            float left = -1f;
            for (int i = 0; i < b.Length; i++)
            {
                var c = b[i].condition;
                if (c.toBeRemoved || !AICombatFacts.IsBurning((int)c.conditionData.conditionID, c.conditionData.conditionID.ToString()) || c.conditionData.value <= 0) continue;
                if (left < 0f) { try { foreach (var rc in AIItems.RunningConditions(server, player)) if (AICombatFacts.IsBurning((int)rc.id, rc.id.ToString())) left = Math.Max(left, rc.left); } catch { } }
                int ticks = AICombatFacts.SeenBurnTicks(left, CombatScriptParams.Default);
                int dot = c.conditionData.value * ticks;
                curDot += dot;
                curPerTick += c.conditionData.value;
                if (dot > st.DotSeen) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dot seen {c.conditionData.conditionID} id={(int)c.conditionData.conditionID} value={c.conditionData.value} left={(left >= 0f ? left.ToString("F1") + "s" : "not timed")} ticks={ticks} → {dot} (was {st.DotSeen}; the default {CombatScriptParams.Default.RangedDotTick}×{CombatScriptParams.Default.RangedDotTicks})"); st.DotSeen = dot; }
            }
            st.DotNow = curDot;
            st.DotPerTick = curPerTick;
            st.DotUncertain = false;
            AIVitals.SetBurnDotNow(curDot);
        }
        catch
        {
            // Keep the last valid DotNow / DotPerTick when reading conditions fails.
            st.DotUncertain = true;
        }
    }

    private static void MySlowRead(EntityManager em, Entity player, float now, Reads st)
    {
        st.MySlowAt = now;
        var conds = new List<(int id, int value)>();
        try
        {
            if (em.HasBuffer<ConditionsBuffer>(player))
            {
                var b = em.GetBuffer<ConditionsBuffer>(player, true);
                for (int i = 0; i < b.Length; i++)
                {
                    var c = b[i].condition;
                    if (c.toBeRemoved) continue;
                    int id = (int)c.conditionData.conditionID;
                    if (id == 2 || id == 7 || id == 35) conds.Add((id, c.conditionData.value));   // 검수 1 S3: not 18 (ApplySlowedBySlime is the attacker's)
                }
            }
        }
        catch { }
        float m = AICombatJump.SlowMult(conds);
        string text = string.Join(",", conds.ConvertAll(c => $"{(ConditionID)c.id}:{c.value}"));
        // TPC 실기 결함 3 (no slow line in the whole run while the walk read 0.6 ×): the line when my multiplier, my conditions OR the
        // cell under me changed — with the game's summed movement speed effect, to tell which condition a slime floor puts on
        float cell = st.Ground.Built && st.Ground.IsSlowAt(st.Me.x, st.Me.z) ? JumpProfile.Red.SlowCellMult : 1f;
        if (AICombatJump.SlowLineDue(st.MySlow, st.MySlowCell, st.MySlowText, m, cell, text))
        {
            int ms = 0; try { ms = EntityUtility.GetConditionEffectValue(ConditionEffect.MovementSpeed, player, em.World); } catch { }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT slow me={m:F2} cell={cell:F2} conds=[{text}] moveSpeedEffect={ms} walk={CombatScriptParams.Default.Walk * m * cell:F2} (3.8: the jump body's walk; 1.00 = none)");
        }
        st.MySlow = m; st.MySlowText = text; st.MySlowCell = cell;
    }

    // My real walk speed now, tiles/s (AICombatMany.RealWalk), as the game's PlayerVelocityCalculationSystem slows a walk: the summed movement
    // effect (the slow floor under me is in it) and the slow-down while the held weapon is wound up; 0 while I am snared or stunned. -1: not read.
    public static float RealWalk(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<SummarizedConditionEffectsBuffer>(player)) return -1f;
            int effect = EntityUtility.GetConditionEffectValue(ConditionEffect.MovementSpeed, player, em.World);
            bool held = EntityUtility.GetConditionEffectValue(ConditionEffect.Snared, player, em.World) > 0 || EntityUtility.GetConditionEffectValue(ConditionEffect.Stunned, player, em.World) > 0;
            float windup = 1f;
            if (em.HasComponent<PlayerEquipment.EquipmentSlotCD>(player))
            {
                var slot = em.GetComponentData<PlayerEquipment.EquipmentSlotCD>(player);
                bool slowed = slot.warmupTimer.isRunning;
                if (!slowed && slot.windupTimer.isRunning && em.HasComponent<EquippedObjectCD>(player))
                {
                    Entity prefab = em.GetComponentData<EquippedObjectCD>(player).equipmentPrefab;
                    slowed = prefab != Entity.Null && em.HasComponent<SecondaryUseCD>(prefab) && em.GetComponentData<SecondaryUseCD>(prefab).hasSecondaryUse;
                }
                if (slowed) windup = slot.windupMovementSpeedMultiplier;
            }
            return AICombatMany.RealWalk(effect, windup, CombatScriptParams.Default, held);
        }
        catch { return -1f; }
    }

    // What an enemy's zone is made of, for a line (made when a line needs it, not every frame — 구현 검수 1b-1 B3).
    public static string ZoneOf(Foe f, Reads st)
    {
        var P = CombatScriptParams.Default; var k = f.Kind;
        float lg = AICombatScript.Lunge(k.LungeMax, k.LungeSpeed, P, out string lsrc);
        return k.Centre >= 0f && k.Radius > 0f
            ? $"{k.Centre:F2}+{k.Radius:F2}+lunge{lg:F2}({lsrc})+body{st.BodyRadius:F2}({(st.BodyAssumed ? "assumed,read0" : "read")})+{P.ZonePad:F2}"
            : $"range{math.max(0f, k.Reach):F2}+body{st.BodyRadius:F2}({(st.BodyAssumed ? "assumed,read0" : "read")})+{P.UnknownReachPad:F2}(shape_not_read)";
    }

    // design 2.3's T(e) input for one enemy
    public static CombatFoeRead ReadOf(Foe f, Reads st, float now)
        => new CombatFoeRead
        {
            Phase = f.Phase, PhaseLeft = f.PhaseLeft, HitDone = f.HitDone, CooldownLeft = f.CooldownLeft, Anticipation = f.Kind.Anticipation,
            SinceTellEnd = double.IsNaN(f.TellEndAt) ? -1f : (float)(st.T - f.TellEndAt),
            CooldownMin = f.Kind.CooldownMin, Range = f.Kind.Reach, BodyRadius = st.BodyRadiusRead, Dist = f.Dist, Blocked = f.Blocked,
            HitMeAgo = f.HitMeAt > -900f ? now - f.HitMeAt : -1f,
        };

    // ---- the walk map (design 2.2): the open cells around me — a walkable tile, no object on it, no shut door — read again
    // after GroundSeconds or when my tile changed. Only a walking body asks (the watch and a standing body never read it).
    public static CombatGround Ground(World server, Entity player, Reads st, float now)
    {
        var P = CombatScriptParams.Default;
        var g = st.Ground;
        if (!g.ReadDue(st.Me.x, st.Me.z, now, P.GroundSeconds)) return g;   // (a failed read is tried again after the period, not on every frame)
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            using (AIFrameProf.S("combat.ground"))
            {
                var tr = new AITileReader(server);
                HashSet<int2> objects = null;
                try { objects = AIObjects.BlockedInViewAt(server, player, st.Me); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: walk map — objects not read (tiles and doors only)", e); }
                // 1b-2 (measured: free runs changed from run to run, refused=(x,y):object on bare ground): BlockedInViewAt counts a
                // critter's tile (worms, fireflies) as blocked. A critter does not stop a walk: its tile is open here.
                if (objects != null && objects.Count > 0)
                {
                    try
                    {
                        Queries(server);
                        using (var cr = _critterQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                            for (int c = 0; c < cr.Length; c++) objects.Remove(AIBody.TileOf(cr[c].Position));
                    }
                    catch { }
                }
                bool onBoat = AIBoat.IsRiding(server, player);
                var centre = AIBody.TileOf(st.Me);
                Dictionary<int2, DoorFact> doors = null;
                try { doors = AIDoorFacts.InWindowFactsLastByTile(server, centre, g.Half); } catch { }
                g.Build(st.Me.x, st.Me.z, now, (int x, int y, out byte cell, out bool slow, out bool lineShut, out bool damageFloor, out bool naturalFloor) =>
                {
                    naturalFloor = false;
                    var t = new int2(x, y);
                    _groundLayersScratch.Clear();
                    tr.Read(t, out var cl, _groundLayersScratch);
                    if (onBoat ? !AIBoat.IsWater(cl) : !cl.Walkable)
                    {
                        cell = CombatGround.Tile;
                        slow = false;
                        lineShut = cl.ShutsLine;
                        damageFloor = false;
                        return;
                    }
                    if (doors != null && doors.TryGetValue(t, out var dv)) cell = dv.IsOpen ? CombatGround.Open : CombatGround.Door;
                    else if (objects != null && objects.Contains(t)) cell = CombatGround.Object;
                    else cell = CombatGround.Open;
                    lineShut = cell == CombatGround.Object || cell == CombatGround.Door;
                    slow = false;
                    damageFloor = false;
                    if (cell == CombatGround.Open)
                    {
                        naturalFloor = AIHoeFloor.IsNaturalFloorTileType(cl.Top.tileType);
                        slow = IsSlowTop(cl.Top);
                        for (int k = 0; k < _groundLayersScratch.Count; k++)
                        {
                            var ly = _groundLayersScratch[k];
                            if (AIHazardStep.IsDamageFloor((int)ly.tileType, ly.tileset))
                            {
                                damageFloor = true;
                                break;
                            }
                        }
                    }
                });
            }
        }
        catch (Exception e)
        {
            g.Failed(now);
            if (now - _groundErrAt >= 30f) { _groundErrAt = now; AIPlayerSpikeMod.LogError($"combat script: walk map read failed ({g.Fails} failed reads so far; tried again every {P.GroundSeconds:F2} s, this line at most every 30 s; {(g.Built ? "the last good map stays in use" : "no map: no step is open")})", e); }
        }
        st.GroundCost.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
        return g;
    }
    // (2b: the weapon pick and the ranged check moved to S/AICombatArms.cs — hotbar and bag, tools included)

    // what a refused cell is, for the log: "(x,y):tile=wall" / "(x,y):object" / "(x,y):door"
    public static string CellText(World server, int x, int y, byte why)
    {
        string what = CombatGround.WhyWord(why);
        if (why == CombatGround.Tile) { try { what += "=" + new AITileReader(server).Top(new int2(x, y)).tileType; } catch { } }
        return $"({x},{y}):{what}";
    }
}

// Classification and attack-zone size used by damage attribution and the safe spacing walk.
public static class AIEnemyTell
{
    private enum TellKind { None, Melee, Jump, Range, Charge }
    private struct Kind { public TellKind kind; public float range, touch; }
    private static readonly Dictionary<ObjectID, Kind> _kinds = new Dictionary<ObjectID, Kind>();
    private const int MeleeRange = 645227842, JumpRangeSq = -1114162272;

    public static bool IsRanged(EntityManager em, Entity e, ObjectID id) => KindOf(em, e, id).kind == TellKind.Range;

    private static Kind KindOf(EntityManager em, Entity e, ObjectID id)
    {
        if (_kinds.TryGetValue(id, out var k)) return k;
        k = new Kind { kind = TellKind.None, range = -1f };
        try
        {
            bool hasPr = em.HasComponent<ObjectPropertiesCD>(e);
            var pr = hasPr ? em.GetComponentData<ObjectPropertiesCD>(e) : default;
            if (em.HasComponent<ChargeAttackStateCD>(e)) k.kind = TellKind.Charge;
            else if (em.HasComponent<MeleeAttackStateCD>(e))
            {
                k.kind = TellKind.Melee;
                if (hasPr && pr.TryGet<float>(MeleeRange, out float r)) k.range = r;
            }
            else if (em.HasComponent<JumpAttackStateCD>(e))
            {
                k.kind = TellKind.Jump;
                if (hasPr && pr.TryGet<float>(JumpRangeSq, out float r2) && r2 > 0f) k.range = math.sqrt(r2);
            }
            else if (em.HasComponent<RangeAttackStateCD>(e)) k.kind = TellKind.Range;
            if (em.HasComponent<TouchAttackCD>(e)) k.touch = math.max(0.1f, em.GetComponentData<TouchAttackCD>(e).hitRadius);
        }
        catch (Exception ex) { AIPlayerSpikeMod.Log($"TELL {id}: kind read failed ({ex.GetType().Name})"); }
        _kinds[id] = k;
        return k;
    }

    // 전투-근접결함 review fix 8: the keep-away zone from the kind and reach only (KindOf, no state reads); a read failure is the
    // default zone
    public static float ZoneRadius(EntityManager em, Entity e, ObjectID id)
    {
        try { var k = KindOf(em, e, id); return AIKeepAwayPick.ZoneRadius(k.kind == TellKind.Melee || k.kind == TellKind.Jump, k.range, k.touch); }
        catch (Exception) { return AIKeepAwayPick.ZoneRadius(false, 0f, 0f); }
    }
}
