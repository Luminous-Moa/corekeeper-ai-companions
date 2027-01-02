// CombatScriptSkill — 원거리 R1 (2026-11-23; 전투 전종 설계 개정 2, 4절 · 6절 단계 8 = design-2c.md 2c-1; R0 측정 result.md): the
// fighting body with our straight-shot ranged weapon. The decisions are Core's (Core/AICombatFire.cs: the line, the shot gate, the recoil,
// the fates and the stop rules; Core/AICombatBody.cs Ranged: the body); here the reads into them, the hand, the walk and the lines.
//   - Fight (S/AICombatScriptSkill.cs) comes here while CombatScriptState.Ranged (taken with the ranged weapon: AIBrain.CombatScript.cs
//     CombatScriptRangedTake). The doors, the escape rows (1대 이탈, reckoned with the shot), the eat are the fighting body's own; the
//     safety layer and the dodge layer (the melee wind-up dodged back, a straight shot side-stepped — RangeOver, a jump's landing — the
//     jump body's DodgeOnly) are the same as with the melee weapon: one body a fight, the weapon one slot of its attack layer (4.6).
//   - KeepRanged: a ranged pick still in the bag into the hotbar (the melee slot kept); worn (RangedWearShots or fewer left) or broken →
//     another ranged candidate, else the melee weapon, else run away (4.5); 8 s of shots with no damage → melee if any, else run away
//     (design-2c 8.2-4); an enemy taken as one I cannot walk to is looked at again every second — a way open → melee (3.2 ①)
//   - ShotWatch: a shot = the RangeWeaponSlot cooldown started while the ranged weapon is in the hand; its projectile (mine, new within
//     ShotFateSeconds) is followed to its end: the fate (8.1), the stop rules (8.2), one line each.
// Lines: COMBAT-SCRIPT program … body=ranged / fireline … (when it changes) / shot … (each shot) / shot end … (its fate) / wield … (a mode
// change) / body … (the state changes, with shot=<why not>); the round line's  mode= shots= shotHits= … (CombatScriptShootRound).
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public sealed partial class CombatScriptSkill
{
    private bool _shStarted; private string _shLineSaid; private float _shLineAt = -99f; private FireLineOut _shLine; private int _shMeX = int.MinValue, _shMeY, _shFoeX, _shFoeY; private Entity _shFoe;
    private uint _shStart0; private bool _shStartSet; private float _shStretchAt = -1f; private int _shStretchShots;
    private float _shReachAt = -99f, _shKeepAt = -99f, _shSwapAt = -99f; private bool _shFarSaid, _shLastWeaponLost; private float _shLastShotAt = -99f, _shFarSince = -1f, _shShutSince = -1f, _shShutDist, _shSeekAt = -1f, _shKiteShutSince = -1f; private int _shSeeks; private bool _shSeeking; private int _shSeekX, _shSeekY; private float _shUnderSince = -1f, _shUnderDist, _shLrAt = -99f; private CombatBodyState _shSaid = CombatBodyState.Idle; private string _shWhySaid = ""; private float _shBodyAt = -99f;

    private void UpdateKiteLineShut(bool lineOpen, float now)
    {
        if (lineOpen) { _shKiteShutSince = -1f; _st.LineShutFor = 0f; return; }
        if (_shKiteShutSince < 0f) _shKiteShutSince = now;
        _st.LineShutFor = now - _shKiteShutSince;
    }
    private sealed class ShotTrack { public int N; public float At, D; public Entity E = Entity.Null, Target; public int Hp0; public float2 From, Last; public bool Found; public string Other = ""; public bool HitTarget; public bool LastResort; public float EndAt = -1f; public float MeX, MeY; public int Dmg; }
    private readonly List<ShotTrack> _shots = new List<ShotTrack>();
    private readonly HashSet<Entity> _shSeen = new HashSet<Entity>();
    private readonly Dictionary<Entity, int> _shTargetHp = new Dictionary<Entity, int>();
    private readonly List<Entity> _shTargetKeys = new List<Entity>();
    private Entity _shPlayer = Entity.Null;
    private int _shActiveFrame = -1;
    private static EntityQuery _projQ, _cattleQ, _petQ, _critQ, _ntQ; private static World _shQWorld;

    private static void ShootQueries(World server)
    {
        if (_shQWorld == server && server.IsCreated) return;
        var em = server.EntityManager;
        _projQ = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<OwnerReferenceCD>());
        _cattleQ = em.CreateEntityQuery(ComponentType.ReadOnly<CattleCD>(), ComponentType.ReadOnly<LocalTransform>());
        _petQ = em.CreateEntityQuery(ComponentType.ReadOnly<PetCD>(), ComponentType.ReadOnly<LocalTransform>());      // 검수 r1-1 S3
        _critQ = em.CreateEntityQuery(ComponentType.ReadOnly<CritterCD>(), ComponentType.ReadOnly<LocalTransform>());
        _ntQ = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>());
        _shQWorld = server;
    }

    // ---- the line from me to the foe (Core/AICombatFire.FireLine over the walk map and the tiles; the learned blocks of the fight).
    // A walk-map cell: open → clear, an object → object, a shut door → door, a tile I cannot walk → the tiles (an arrow wall or a wall layer
    // shuts; a fence, water, a pit, a root, bare ore do not — 2c-0 measured). Beyond the walk map only the tiles are read (objects not).
    internal static FireLineOut FireLineOf(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe foe, FireMemory mem, float now)
        => FireLineToPoint(server, player, sense, foe.E, foe.Pos.x, foe.Pos.z, mem, now, sense.Me.x, sense.Me.z);
    // 원거리 R2 (design-2c 6): the same line from another place (a cell the line seek looks at)
    internal static FireLineOut FireLineFrom(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe foe, FireMemory mem, float now, float fromX, float fromY)
        => FireLineToPoint(server, player, sense, foe.E, foe.Pos.x, foe.Pos.z, mem, now, fromX, fromY);

    // Evaluates a projectile fire line from (fromX, fromY) to (targetX, targetY), skipping targetEntity in enemy-body checks.
    internal static FireLineOut FireLineToPoint(World server, Entity player, AICombatSense.Reads sense, Entity targetEntity, float targetX, float targetY, FireMemory mem, float now, float fromX, float fromY)
    {
        var P = CombatScriptParams.Default;
        var g = sense.Ground;
        var tr = new AITileReader(server);
        FireCell cell(int x, int y)
        {
            byte c = g != null && g.Built ? g.Cell(x, y) : CombatGround.Outside;
            if (c == CombatGround.Open) return FireCell.Clear;
            if (c == CombatGround.Object) return FireCell.Object;
            if (c == CombatGround.Door) return FireCell.Door;
            try
            {
                tr.Read(new int2(x, y), out var cl);
                return cl.ShutsLine ? FireCell.Wall : FireCell.Clear;
            }
            catch { return FireCell.Unread; }
        }
        var bodies = new List<FireBody>();
        foreach (var f in sense.Foes) if (f.E != targetEntity) bodies.Add(new FireBody { X = f.Pos.x, Y = f.Pos.z, Kind = FireBodyKind.Enemy, Name = f.Name });
        try
        {
            ShootQueries(server);
            // 검수 r1-1 S3: the game stops a shot at any non-enemy, non-tile body with a position (ProjectileSystem's sphere cast, layer 1, the
            // owner left out): cattle, pets, critters. A player (the host, a mate) passes with PvP off (2c-0 measured) — not listed.
            // R1 실기 결함 2 (13 false shuts, all creature:critter — YellowFirefly): the game's stop is a sphere cast with CollidesWith = 1
            // (ProjectileSystem.cs:297-311) — a body stops a shot only when it has a PhysicsCollider whose filter belongs to layer 1. A pet or a
            // critter counts only then (read per kind once: ShotStops); cattle are enemies to that cast (EnemyAuthoring) but are hit and stop it
            // by the damage cast (2c-0 measured) — always counted
            var em = server.EntityManager;
            void Add(EntityQuery q, string name, bool check)
            {
                using (var es = q.ToEntityArray(Allocator.Temp))
                    foreach (var e in es)
                    {
                        if (!em.Exists(e)) continue;
                        var pos = em.GetComponentData<LocalTransform>(e).Position;
                        if (math.distance(pos.xz, sense.Me.xz) > P.ShootMaxTiles + 2f) continue;
                        string kind = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : name;
                        if (check && !ShotStops(em, e, kind, name)) continue;
                        bodies.Add(new FireBody { X = pos.x, Y = pos.z, Kind = FireBodyKind.Creature, Name = kind });
                    }
            }
            Add(_cattleQ, "cattle", false); Add(_petQ, "pet", true); Add(_critQ, "critter", true);
        }
        catch { }
        return AICombatFire.FireLine(fromX, fromY, targetX, targetY, AICombatFire.WithLearned(cell, mem, now), bodies, P);
    }

    // R1 실기 결함 2: whether a body of this kind stops a shot — a PhysicsCollider on layer 1 (the projectile's stop cast); once per kind, one line
    private static readonly System.Collections.Generic.Dictionary<string, bool> _stops = new System.Collections.Generic.Dictionary<string, bool>();
    private static bool ShotStops(EntityManager em, Entity e, string kind, string what)
    {
        if (_stops.TryGetValue(kind, out bool v)) return v;
        string why;
        if (!em.HasComponent<Unity.Physics.PhysicsCollider>(e)) { v = false; why = "no collider"; }
        else
        {
            var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
            if (!pc.IsValid) { v = false; why = "collider invalid"; }
            else { uint b = pc.Value.Value.GetCollisionFilter().BelongsTo; v = (b & 1u) != 0; why = $"belongsTo=0x{b:X}"; }
        }
        _stops[kind] = v;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT fireline body kind={kind} ({what}) stops={(v ? 1 : 0)} ({why}; the projectile's stop cast collides with layer 1) (원거리 R1 실기 결함 2, once per kind)");
        return v;
    }

    // the line to the target, again every FireLineSeconds or when my tile / its tile changed; one line when it changes
    private FireLineOut FireNow(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        var P = CombatScriptParams.Default;
        int mx = AICombatFire.CellOf(sense.Me.x), my = AICombatFire.CellOf(sense.Me.z), fx = AICombatFire.CellOf(target.Pos.x), fy = AICombatFire.CellOf(target.Pos.z);
        if (target.E == _shFoe && now - _shLineAt < P.FireLineSeconds && mx == _shMeX && my == _shMeY && fx == _shFoeX && fy == _shFoeY) return _shLine;
        GroundNow(server, player, sense, now);
        _shLine = FireLineOf(server, player, sense, target, _st.Fire, now);
        _shLineAt = now; _shFoe = target.E; _shMeX = mx; _shMeY = my; _shFoeX = fx; _shFoeY = fy;
        string said = _shLine.Text();
        if (said != _shLineSaid)
        {
            _shLineSaid = said;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT fireline fight=#{_st.FightN} e={target.E.Index} from=({sense.Me.x:F1},{sense.Me.z:F1}) to=({target.Pos.x:F1},{target.Pos.z:F1}) d={target.Dist:F2} {said}");
        }
        return _shLine;
    }

    private static uint RangedStart(World server, Entity player) { RangedLeft(server, player, out uint s); return s; }

    // ---- 원거리 R2: the melee weapon in the hand — back to the ranged one. 4.3 row 5 (careful: the hits I can take ≤ 2, the line open);
    // E1 (design-2c 5.5): a ranged-first fight whose enemy is SwitchBackTiles off for SwitchBackSeconds and comes at me, MaxSwitchBacks a fight
    private bool ToRangedMaybe(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        var P = CombatScriptParams.Default;
        if (target == null || _st.RangedSlot < 0) return false;   // 검수 S6: a ranged pick in the bag is moved into the hotbar by KeepRanged once it is the hand
        bool jump = JumpKind(target);
        float chase = target.Kind != null && target.Kind.Chase > 0f ? target.Kind.Chase : P.FoeChaseFallback, reach = target.Kind != null && target.Kind.Reach > 0f ? target.Kind.Reach : P.FoeReachFallback;
        if (target.Dist > P.SwitchBackTiles) { if (_shFarSince < 0f) _shFarSince = now; } else _shFarSince = -1f;
        string why = null;
        if (AICombatFire.Careful(_st.HitsICanTakeNow, P) && (_st.Category == CombatFightCategory.Melee1 || _st.Category == CombatFightCategory.Ranged || jump)) why = "careful";
        else if (_st.RangedFirst && AICombatFire.SwitchBack(target.Dist, _shFarSince >= 0f ? now - _shFarSince : 0f, _st.SwitchBacks, target.TargetsMe, chase, reach, P)) why = "back";
        if (why == null) return false;
        // R2 검수 B1: the ranged weapon still usable, the melee change not one that stays, MaxSwitchBacks, SwitchBackSeconds since the last change
        var ra = AICombatArms.RangedAt(server, player, _st.RangedSlot);
        bool armOk = _st.RangedSlot >= 10 || AICombatFire.RangedOk(ra, out _) && !AICombatFire.Worn(ra, P);
        if (!AICombatFire.BackOk(true, armOk, _st.MeleeWhy, _st.SwitchBacks, now - _st.SwapAt, P)) return false;
        if (!FireNow(server, player, sense, target, now).Open) return false;
        _st.Ranged = true; _st.Wields++; _shSwapAt = now; _st.SwapAt = now; _shFarSince = -1f; _st.SwitchBacks++;
        _st.RangedWhy = why == "back" ? "first" : "careful";
        _body.Reset(); _shSaid = CombatBodyState.Idle;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=ranged why={why}:{target.Dist:F1} slot{_st.MeleeSlot}->slot{_st.RangedSlot} hitsICanTake={(_st.HitsICanTakeNow == int.MaxValue ? "?" : _st.HitsICanTakeNow.ToString())} backs={_st.SwitchBacks} wields={_st.Wields} (원거리 R2 {(why == "back" ? "E1: 5 tiles off for 1 s, coming" : "4.3 row 5: one hit from the leave")})");
        return true;
    }

    // Switches to an available ranged weapon for a named combat reason (e.g., jump-dry).
    private bool TrySwitchToRangedFor(World server, Entity player, float now, string why, out int rSlot)
    {
        rSlot = AICombatArms.PickRanged(server, player, _st, why, out var rArm);
        if (rSlot < 0) return false;
        _st.RangedSlot = rSlot;
        _st.RangedRecoil = rArm.Recoil;
        _st.Ranged = true;
        _st.RangedWhy = why;
        _st.Wields++;
        _st.SwitchBacks++;
        _shSwapAt = now;
        _st.SwapAt = now;
        return true;
    }

    // the ranged weapon's own cooldown (SyncedPlayerSharedCooldownTimersCD[RangeWeaponSlot]): seconds left (0 none) and its start tick
    private static float RangedLeft(World server, Entity player, out uint startTick)
    {
        startTick = 0;
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<SyncedPlayerSharedCooldownTimersCD>(player)) return 0f;
            var b = em.GetBuffer<SyncedPlayerSharedCooldownTimersCD>(player, true);
            int i = (int)SyncedSharedCooldownType.RangeWeaponSlot; if (i < 0 || i >= b.Length) return 0f;
            var t = b[i].cooldown;
            startTick = t.startTick.SerializedData;
            if (!t.isRunning) return 0f;
            ShootQueries(server);
            if (_ntQ.CalculateEntityCount() != 1) return 0f;
            var tick = _ntQ.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
            if (!tick.IsValid) return 0f;
            int rem = (int)t.targetTicks - t.GetElapsedTicks(tick);
            return math.max(0, rem) / (float)AIMotion.TickRate(server);
        }
        catch { return 0f; }
    }

    // ---- R1 실기 결함 3: the last resort — no way to run, no weapon the body fights with: a non-candidate ranged weapon (the chakram, a staff,
    // a mortar …) is shot with the ranged body (the dodges are the same; its fates teach no stop rule). Bare hands are not used (the game's
    // empty-hand hit is not read; the hold dodges). true: taken
    internal static bool LastResortPick(World server, Entity player, CombatScriptState st, float now, string why)
    {
        if (st.HasArm) return false;
        var P = CombatScriptParams.Default;
        var arms = AICombatArms.ReadRanged(server, player);
        int k = AICombatFire.PickLastResort(arms, P);
        if (k < 0) return false;
        var a = arms[k];
        st.RangedSlot = a.Slot; st.Ranged = true; st.RangedLast = true; st.RangedWhy = "lastResort"; st.RangedRecoil = a.Recoil; st.Wields++;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{st.FightN} to=ranged why=lastResort slot{a.Slot}:{a.Id} candidate={(AICombatFire.RangedOk(a, out string w) ? 1 : 0)}{(w != "" ? "(" + w + ")" : "")} cannotFlee='{why}' — no way to run and no weapon the body fights with: the ranged weapon there is shot (R1 실기 결함 3)");
        return true;
    }

    // ---- 4.5 · design-2c 8.2-4 · 3.2 ①: the ranged weapon kept (a leave's reason, or null; a switch to melee sets _st.Ranged false)
    private string KeepRanged(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        string res = KeepRanged(server, player, sense, target, now, out bool lost);
        _shLastWeaponLost = lost;
        return res;
    }
    private string KeepRanged(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out bool weaponLost)
    {
        weaponLost = false;
        var P = CombatScriptParams.Default;
        int s = _st.RangedSlot;
        if (s >= 10)
        {
            int h = AICombatArms.ToHotbar(server, player, s, _st.MeleeSlot, -1, out string swap);
            if (h >= 0) { _st.RangedSlot = h; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bag ranged slot{s}->slot{h} ({swap})"); }
            else if (!ToMelee(server, player, target, now, "bag-no-room"))
            {
                var ba = AICombatArms.RangedAt(server, player, s);
                bool hasHealthy = (AICombatFire.RangedOk(ba, out _) && !AICombatFire.Worn(ba, P))
                    || AICombatArms.PickRangedQuiet(server, player, s) >= 0
                    || AICombatArms.Spare(server, player, -1);
                weaponLost = _st.RangedKiteOnly || !hasHealthy;
                return "원거리 무기를 꺼낼 핫바 칸이 없고 근접 무기도 없음";
            }
            return null;
        }
        if (now - _shKeepAt < P.RuleSeconds) return null;
        _shKeepAt = now;
        var a = AICombatArms.RangedAt(server, player, s);
        string bad = ""; bool ok = s >= 0 && (_st.RangedLast ? AICombatFire.LastResortOk(a, P) || a.Type == "RangeWeapon" && !a.Broken && a.Read : AICombatFire.RangedOk(a, out bad)), worn = ok && AICombatFire.Worn(a, P);
        // R2 검수 S4: the last resort — once 'cannot flee' is over, the flight is asked again every LastResortRecheckSeconds
        if (!_st.BaseFight && _st.RangedLast && !_st.CannotFlee(now) && now - _shLrAt >= P.LastResortRecheckSeconds)
        {
            _shLrAt = now;
            if (!AICombatRules.CannotFleeNow(sense, _st, now, true) && FleeCanStart(server, player, sense, target, _st, now, true))
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=none why=lastResortOver slot{_st.RangedSlot} — a way to run was found: the flight starts (R2 검수 S4)");
                _st.Ranged = false; _st.RangedLast = false; _st.RangedSlot = -1; _st.Wields++;
                _st.FleeOrder = true; _st.FleeHealth = false; _st.FleeWhy = "마지막 수단 끝 — 달아날 길이 생김";
                return null;
            }
        }
        if (_st.RangedLast && (!ok || worn))
        {
            // the last resort worn / gone: another one, else nothing in the hand (the hold dodges)
            int k2 = AICombatFire.PickLastResort(AICombatArms.ReadRanged(server, player), P, s);
            var arms2 = AICombatArms.ReadRanged(server, player);
            if (k2 >= 0) { _st.RangedSlot = arms2[k2].Slot; _st.RangedRecoil = arms2[k2].Recoil; _st.Wields++; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=ranged why=lastResort:{(worn ? "durability:" + a.Durability : "gone")} slot{s}->slot{_st.RangedSlot}:{arms2[k2].Id}"); }
            else { _st.Ranged = false; _st.RangedLast = false; _st.RangedSlot = -1; _st.Wields++; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=none why=lastResort:{(worn ? "durability:" + a.Durability : "gone")} — no ranged weapon left: the hold dodges"); }
            return null;
        }
        if (!ok || worn)
        {
            string why = worn ? $"durability:{a.Durability}" : s < 0 ? "none" : "gone:" + bad;
            int k = AICombatArms.PickRanged(server, player, _st, why, out var arm, s);
            if (k >= 0)
            {
                if (k >= 10)
                {
                    int h = AICombatArms.ToHotbar(server, player, k, _st.MeleeSlot, s >= 0 && s < 10 ? s : -1, out _);
                    if (h < 0)
                    {
                        if (ToMelee(server, player, target, now, why)) return null;
                        weaponLost = true;
                        return "원거리 무기 " + why + " — 예비를 꺼낼 칸이 없고 근접 무기도 없음";
                    }
                    k = h;
                }
                _st.RangedSlot = k; _st.RangedRecoil = arm.Recoil; _st.WeaponSwaps++; _st.Wields++;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=ranged why={why} slot{s}->slot{k}:{arm.Id} (4.5: the same kind's spare)");
                return null;
            }
            if (ToMelee(server, player, target, now, why)) return null;
            weaponLost = true;
            return $"원거리 무기 {why} — 바꿀 원거리·근접 무기 없음";
        }
        // design-2c 8.2-4: shots with no damage on the target (⑥r: its own progress clock — design 3.8 I5)
        if (_st.Category != CombatFightCategory.ManyRanged && _shStretchShots > 0 && AICombatFire.RangedStuck(_shStretchShots, now - Math.Max(_st.TargetHpAt, _shStretchAt), P))
        {
            string why = $"noProgress:{AIFmt.F(now - Math.Max(_st.TargetHpAt, _shStretchAt), 0)}s/{_shStretchShots}shots";
            _shStretchShots = 0; _shStretchAt = now;
            if (ToMelee(server, player, target, now, why)) return null;
            if (_st.BaseFight && !_st.GuardOnly && !IsStuckBoss(target)) return null;
            return $"원거리 진척 없음 — {AIFmt.F(P.RangedStuckSeconds, 0)}초 동안 쏘아도 대상 체력 그대로, 근접 무기 없음";
        }
        // 3.2 ①: an enemy taken as one I cannot walk to — a way open now: the melee weapon
        if (_st.RangedWhy == "unreachable" && _st.MeleeSlot >= 0 && target != null && now - _shReachAt >= P.ReachRecheckSeconds)
        {
            _shReachAt = now;
            var r = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, target.Pos), target.Id, target.E);
            bool open = r.kind == ReachKind.Open || r.kind == ReachKind.Door, near = open && AICombatFire.ReachNear(r.steps, target.Dist, P);
            if (near) ToMelee(server, player, target, now, "reach:" + r.kind + ":" + r.steps);
            else if (open && !_shFarSaid) { _shFarSaid = true; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} stay=ranged why=reachFar:{r.kind}:{r.steps} d={target.Dist:F1} — the way is open but {r.steps} steps > {P.ReachSwitchFactor:0.#} × {target.Dist:F1} + {P.ReachSwitchPad:0} (검수 r1-1 S4: the melee body walks straight; a long way round is not walked)"); }
            if (!open) _shFarSaid = false;
        }
        return null;
    }
    internal static string ToMeleeLogNote(string why)
    {
        string w = why ?? "";
        if (w.StartsWith("reach", StringComparison.Ordinal)) return "3.2 ① the way is open";
        if (w.StartsWith("noProgress", StringComparison.Ordinal)) return "design-2c 8.2-4";
        if (w.StartsWith("durability:", StringComparison.Ordinal) || w.StartsWith("gone:", StringComparison.Ordinal)
            || w == "none" || w == "bag-no-room") return "4.5 the ranged weapon is worn / gone";
        if (w == "many-corner" || w == "guard-many-corner" || w == "cornered") return "cornered / blocked";
        if (w == "many-one" || w == "many-ranged-stuck") return "many tactical switch";
        if (w.StartsWith("close:", StringComparison.Ordinal) || w.StartsWith("stall:", StringComparison.Ordinal)
            || w.StartsWith("lineShut", StringComparison.Ordinal) || w == "charge") return "close / line / charge";
        return "tactical switch";
    }

    // the switch to the melee weapon (the picked one, else a pick now); false: none
    private bool ToMelee(World server, Entity player, AICombatSense.Foe target, float now, string why)
    {
        if (_st.RangedKiteOnly) return false;
        if (_st.MeleeSlot < 0)
        {
            int picked = AICombatArms.Pick(server, player, target, _st, now, out _, out _, out _);
            if (picked >= 0)
            {
                _st.MeleeSlot = picked;
                _st.BareHand = false;
            }
            else if (AllowBareHand(target))
            {
                int bslot = AICombatArms.PickBareHand(server, player, _st.RangedSlot, out _);
                if (bslot >= 0)
                {
                    _st.MeleeSlot = bslot;
                    _st.BareHand = true;
                }
            }
        }
        if (_st.MeleeSlot < 0) return false;
        _st.Ranged = false; _st.Wields++; _shSwapAt = now; _st.SwapAt = now; _st.MeleeWhy = why ?? ""; _body.Reset(); _bodySaid = CombatBodyState.Idle; _armAt = -99f;
        string w = _st.MeleeWhy;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=melee why={w} slot{_st.RangedSlot}->slot{_st.MeleeSlot} wields={_st.Wields} (원거리 R1: {ToMeleeLogNote(w)})");
        return true;
    }

    // Detects new ranged shots and delegates active shot tracking to ShotWatchActive.
    private void ShotWatch(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, uint start, bool handReady, in FireLineOut line, in CombatBodyOut o)
    {
        var P = CombatScriptParams.Default;
        var em = server.EntityManager;
        _shPlayer = player;
        if (!_shStartSet) { _shStartSet = true; _shStart0 = start; }
        else if (start != 0 && start != _shStart0)
        {
            _shStart0 = start;
            if (AIBody.HeldHotbarSlot(em, player) == _st.RangedSlot)
            {
                _st.Shots++; _shStretchShots++; if (_shStretchAt < 0f) _shStretchAt = now; _shLastShotAt = now;
                if (!line.Open) _st.ShotsLineShut++;
                Entity targetE = target != null ? target.E : Entity.Null;
                if (target != null && targetE != Entity.Null)
                {
                    bool hasActive = false;
                    foreach (var s in _shots) if (s.Target == targetE) { hasActive = true; break; }
                    if (!hasActive) _shTargetHp[targetE] = target.Hp;
                }
                var sh = new ShotTrack { N = _st.Shots, At = now, D = target != null ? target.Dist : -1f, Target = targetE, Hp0 = target != null ? target.Hp : -1, LastResort = _st.RangedLast, MeX = sense.Me.x, MeY = sense.Me.z };
                _shots.Add(sh);
                AICombatArms.SlotItem(server, player, _st.RangedSlot, out _, out _, out int dur);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT shot fight=#{_st.FightN} n={sh.N} e={(target != null ? target.E.Index : -1)} d={sh.D:F2} line={(line.Wide ? "wide" : line.Open ? "open" : "shut:" + line.Why)} dur={dur} at=({sense.Me.x:F2},{sense.Me.z:F2}) recoil={_st.RangedRecoil:F2}{(_st.RangedRecoil > 0f ? $" need={AICombatFire.RecoilNeed(_st.RangedRecoil, P):F2} back={BackRun(sense, target):F2}" : "")} gate={o.Gate:F3} lead={o.Lead:F3} next={o.NextTell:F2}({o.NextSrc}) foePhase={(target != null ? target.Phase : 0)} hp={sense.Hp} foeHp={(target != null ? target.Hp : -1)}");
            }
        }
        ShotWatchActive(server, player, now, sense);
    }

    private void RecordProjectileHit(EntityManager em, Entity e, ShotTrack sh, AICombatSense.Reads sense)
    {
        var h = em.GetComponentData<ProjectileCD>(e).lastHitEnemy;
        if (h == Entity.Null || sh.Other != "" || sh.HitTarget) return;
        h = AIJumpRead.Resolve(em, h);
        if (h == sh.Target) sh.HitTarget = true;
        else sh.Other = sense.By.ContainsKey(h) ? "enemy" : em.Exists(h) && em.HasComponent<PlayerGhost>(h) ? "player" : em.Exists(h) && em.HasComponent<CattleCD>(h) ? "creature" : "object";
    }

    // Scans owned projectiles to bind new shots and record projectile collision hits before HP-drop attribution.
    private void ScanShotProjectiles(World server, Entity player, float now, AICombatSense.Reads sense, HashSet<Entity> live)
    {
        if (_shots.Count == 0 || server == null || player == Entity.Null || sense == null) return;
        var P = CombatScriptParams.Default;
        var em = server.EntityManager;
        try
        {
            ShootQueries(server);
            using (var ents = _projQ.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    if (em.GetComponentData<OwnerReferenceCD>(e).owner != player) continue;
                    ShotTrack sh = null;
                    foreach (var s in _shots) if (s.E == e) { sh = s; break; }
                    if (sh != null) RecordProjectileHit(em, e, sh, sense);
                    if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;
                    live.Add(e);
                    if (sh == null)
                    {
                        if (_shSeen.Contains(e)) continue;
                        foreach (var s in _shots) if (!s.Found && now - s.At <= P.ShotFateSeconds + P.FirePressSeconds) { sh = s; break; }
                        _shSeen.Add(e); if (_shSeen.Count > 256) _shSeen.Clear();
                        if (sh == null) continue;
                        if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, sense.Me.xz) > 2f) continue;
                        sh.E = e; sh.Found = true; sh.From = em.GetComponentData<LocalTransform>(e).Position.xz;
                    }
                    var lp = em.GetComponentData<LocalTransform>(e).Position.xz;
                    if (sh.Found && math.distance(lp, sh.Last) > 3f && math.lengthsq(sh.Last) > 0f) { live.Remove(e); continue; }
                    sh.Last = lp;
                    RecordProjectileHit(em, e, sh, sense);
                }
        }
        catch { }
    }

    // Tracks HP drops for each distinct target referenced by active shots; outside ranged mode, only confirmed HitTarget shots receive HP-drop damage.
    private void CheckShotTargetDrops(World server, float now, AICombatSense.Reads sense, bool allowUnconfirmedDrop)
    {
        if (_shots.Count == 0 || sense == null) return;
        var P = CombatScriptParams.Default;
        _shTargetKeys.Clear();
        foreach (var s in _shots)
            if (s.Target != Entity.Null && !_shTargetKeys.Contains(s.Target))
                _shTargetKeys.Add(s.Target);
        foreach (var tE in _shTargetKeys)
        {
            int curHp;
            if (sense.By.TryGetValue(tE, out var tf))
            {
                curHp = tf.Hp;
            }
            else
            {
                if (!_shTargetHp.TryGetValue(tE, out int prevCheck) || prevCheck <= 0) continue;
                bool killed = false;
                try { if (server != null) killed = AITargetEnd.How(server.EntityManager, tE, prevCheck, out _) == SkillEnd.Killed; } catch { }
                if (!killed) continue;
                curHp = 0;
            }
            if (_shTargetHp.TryGetValue(tE, out int prevHp) && prevHp > 0 && curHp < prevHp)
            {
                var l = new List<(float, float, bool, int)>(_shots.Count);
                foreach (var s in _shots) l.Add((s.At, s.D, s.HitTarget && s.Target == tE, s.Target == tE ? s.Dmg : 1));
                int k = AICombatFire.DropShot(l, now, P);
                if (k >= 0 && (allowUnconfirmedDrop || (_shots[k].HitTarget && _shots[k].Target == tE)))
                    _shots[k].Dmg += prevHp - curHp;
            }
            _shTargetHp[tE] = curHp;
        }
    }

    // Updates projectiles, per-target HP drops, and fate settlement for in-flight shots at most once per frame.
    private void ShotWatchActive(World server, Entity player, float now, AICombatSense.Reads sense)
    {
        if (_shots.Count == 0 || _shActiveFrame == Time.frameCount) return;
        _shActiveFrame = Time.frameCount;
        if (player != Entity.Null) _shPlayer = player;
        var P = CombatScriptParams.Default;
        var live = new HashSet<Entity>();
        ScanShotProjectiles(server, player, now, sense, live);
        CheckShotTargetDrops(server, now, sense, allowUnconfirmedDrop: _st.Ranged);
        for (int k = _shots.Count - 1; k >= 0; k--)
        {
            var sh = _shots[k];
            bool gone = AICombatFire.ShotOver(sh.Found, !live.Contains(sh.E), sh.At, sh.D, now, P) || now - sh.At > 2.5f;
            if (gone && sh.EndAt < 0f) sh.EndAt = now;
            if (sh.EndAt < 0f || now - sh.EndAt < P.ShotFateSeconds) continue;
            _shots.RemoveAt(k);
            ShotEnd(server, player, sense, sh, now);
        }
        if (_shots.Count == 0) _shTargetHp.Clear();
    }

    // Allows the brain hook to flush pending ranged shots before logging the round summary.
    internal void FlushShotsNow(World server, float now) => ShotFlush(server, now);

    // Settles any remaining tracked shots before skill cleanup or brain round summary.
    private void ShotFlush(World server, float now)
    {
        if (_shots.Count == 0) return;
        var sense = AICombatSense.Cur;
        if (server != null && sense != null)
        {
            ScanShotProjectiles(server, _shPlayer, now, sense, new HashSet<Entity>());
            CheckShotTargetDrops(server, now, sense, allowUnconfirmedDrop: _st.Ranged);
        }
        for (int k = 0; k < _shots.Count; k++)
        {
            var sh = _shots[k];
            if (sh.EndAt < 0f) sh.EndAt = now;
            ShotEnd(server, _shPlayer, sense, sh, now, learn: false);
        }
        _shots.Clear();
        _shTargetHp.Clear();
    }

    private void ShotEnd(World server, Entity player, AICombatSense.Reads sense, ShotTrack sh, float now, bool learn = true)
    {
        var P = CombatScriptParams.Default;
        AICombatSense.Foe tf = null;
        if (sense != null) sense.By.TryGetValue(sh.Target, out tf);
        bool drop = sh.Dmg > 0;
        bool endShut = false; int sx = 0, sy = 0;
        if (server != null && sh.Found && tf != null && sh.Other == "" && !sh.HitTarget)
        {
            // where it ended: its last cell and 0.6 tiles on along its way
            var dir = sh.Last - sh.From; float l = math.length(dir); dir = l > 1e-4f ? dir / l : float2.zero;
            var g = sense.Ground; var tr = new AITileReader(server);
            foreach (var p in new[] { sh.Last, sh.Last + dir * 0.6f })
            {
                int cx = AICombatFire.CellOf(p.x), cy = AICombatFire.CellOf(p.y);
                byte c = g.Built ? g.Cell(cx, cy) : CombatGround.Outside;
                bool shut = c == CombatGround.Object || c == CombatGround.Door;
                if (!shut && c != CombatGround.Open) { try { tr.Read(new int2(cx, cy), out var cl); shut = cl.HasWall || cl.Top.tileType == TileType.wall || cl.Top.tileType == TileType.thinWall || cl.Top.tileType == TileType.greatWall; } catch { } }
                if (shut && !AICombatFire.StopOnLine(sh.MeX, sh.MeY, tf.Pos.x, tf.Pos.z, cx, cy, P)) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT shot end fight=#{_st.FightN} n={sh.N} stop=({cx},{cy}) left out — off the shot's line from ({sh.MeX:F1},{sh.MeY:F1}) to the target (R2 실기 결함 4)"); break; }
                if (shut) { endShut = true; sx = cx; sy = cy; break; }
            }
        }
        var fate = AICombatFire.ShotFateOf(sh.Found, sh.HitTarget, sh.Other, endShut, drop);
        if (fate == CombatShotFate.Hit) _st.ShotHits++; else if (fate == CombatShotFate.Stopped) _st.ShotStopped++; else if (fate == CombatShotFate.Lost) _st.ShotLost++; else if (fate == CombatShotFate.Unread) _st.ShotUnread++; else _st.ShotOther++;
        string changed = !learn || sh.LastResort || _st.RangedLast ? "" : AICombatFire.AfterShot(_st.Fire, fate, sh.MeX, sh.MeY, sx, sy, now, P);
        if (changed != "") _shLineAt = -99f;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT shot end fight=#{_st.FightN} n={sh.N} fate={AICombatFire.FateWord(fate)} d={sh.D:F2} flight={(sh.EndAt - sh.At):F2}s found={(sh.Found ? 1 : 0)}{(sh.Other != "" ? " other=" + sh.Other : "")}{(endShut ? $" stop=({sx},{sy})" : "")} dmg={sh.Dmg}{(changed != "" ? " stopRule=" + changed : "")} (shots {_st.Shots}, hits {_st.ShotHits})");
    }

    // ---- the fighting body with the ranged weapon (Fight comes here after the doors, the weapon, the escape rows and the eat)
    private BodyInput ShootFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool hurt, bool commit, bool safeCombat = false)
    {
        var P = CombatScriptParams.Default;
        var em = server.EntityManager;
        _slot = _st.RangedSlot;
        bool handReady = !eat.Active && _slot >= 0 && _slot < 10 && AIBody.HeldHotbarSlot(em, player) == _slot;
        float cdLeft = RangedLeft(server, player, out uint start);
        if (!_shStarted)
        {
            _shStarted = true; _st.Stance = "싸움: 원거리";
            var a = AICombatArms.RangedAt(server, player, _slot);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=ranged why={_st.RangedWhy} weapon=slot{_slot}:{a.Id} cooldown={a.Cooldown:F2} dur={a.Durability}/{a.MaxDurability} recoil={a.Recoil:F2} recoilNeed={AICombatFire.RecoilNeed(a.Recoil, P):F2} melee={(_st.MeleeSlot >= 0 ? "slot" + _st.MeleeSlot : "-")} shotLen={P.ShotLen:F2} kBow={P.KBow:F2} shootMax={_st.Fire.Max(P):F1} chase={(target != null && target.Kind != null && target.Kind.Chase > 0f ? target.Kind.Chase : P.FoeChaseFallback):F1} walk={P.Walk:F1} jump={(JumpKind(target) ? 1 : 0)} shooter={(Shooter(target) ? 1 : 0)} (원거리 R1)");
        }
        var bi = BodyInput.Idle;
        if (eat.Active) bi.slot = eat.Slot; else if (_slot >= 0 && _slot < 10) bi.slot = _slot;
        if (target == null)
        {
            ShotWatch(server, player, now, sense, null, start, handReady, new FireLineOut(), default);
            _st.Dodging = false;
            float2 escape = float2.zero;
            if (ApplyCombatFloorEscape(server, player, sense, null, now, _rLast.Dodging, ref escape, ref bi.primary))
                bi.move = Walk(server, player, sense, escape, now, avoidHazard: false);
            else StopWalk();
            return bi;
        }
        if (commit && !_st.RangedLast)   // 결함 3: the last resort shoots a charger too (the dodges are the body's)
        {
            // a charging kind is R2's (Keep shots): the melee weapon, else away
            if (ToMelee(server, player, target, now, "charge")) return bi;
            if (_st.GuardOnly) return EndGuardHelp("동료 돕기 중단 — 돌진 종 원거리 불가");
            return Leave(server, player, sense, target, "원거리 R1 — 돌진 종은 원거리로 상대하지 않음(R2)", now);
        }
        var line = FireNow(server, player, sense, target, now);
        UpdateKiteLineShut(line.Open, now);
        bi.face = AIBody.DirTo(sense.Me, target.Pos.xz);
        if (JumpKind(target)) return ShootJump(server, player, now, sense, target, eat, handReady, hurt, line, start, bi);
        // 원거리 R2: the numbers of this enemy for the change to melee and the band
        float chase = target.Kind != null && target.Kind.Chase > 0f ? target.Kind.Chase : P.FoeChaseFallback, reach = target.Kind != null && target.Kind.Reach > 0f ? target.Kind.Reach : P.FoeReachFallback;
        bool first = _st.RangedWhy == "first" && _st.MeleeSlot >= 0;
        bool slow = target.Kind != null && AICombatFire.KeepsOff(target.Kind.Chase, P.Walk, Shooter(target) || target.Kind.Range || target.Kind.RangeMax > 0f, P);
        float keepMin = (slow || _st.RangedKiteOnly) && _st.RangedWhy != "unreachable" ? AICombatFire.KeepMin(false, false, target.Zone, 0f, P) : 0f;
        if (safeCombat) keepMin = Math.Max(keepMin, target.Zone + P.RetryKeepPad);
        float sinceShot = now - _shLastShotAt;
        float swingRest = 0f; try { AIMotion.Swing(server, player, out swingRest, out _, out _); } catch { }
        // design-2c 5.5: the change to melee — within SwitchTiles of the running shot (its swap waits the common cooldown, R0 M6)
        if (first)
        {
            string mw = AICombatFire.ToMeleeWhy(target.Dist, Math.Max(0f, P.ShotLen - sinceShot), sinceShot, chase, reach, line.Open, false, P);
            // R2 검수 S2: under the first shot's distance and it does not come on (it stopped, not targeting me): the sword (it walks in)
            float minShot = AICombatFire.FirstShotMin(chase, reach, P);
            if (target.Dist < minShot) { if (_shUnderSince < 0f) { _shUnderSince = now; _shUnderDist = target.Dist; } } else _shUnderSince = -1f;
            if (mw == "" && AICombatFire.Stalled(_shUnderSince, now, _shUnderDist, target.Dist, P)) mw = "stall:" + target.Dist.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            // R2 실기 결함 3: the line says the switch's threshold then (2.05 long after a shot — the swap waits 0.05 s; 4.3 right after one)
            if (mw != "") mw += $" switchTiles={AICombatFire.SwitchTiles(Math.Max(0f, P.ShotLen - sinceShot), sinceShot, chase, reach, P):F2} sinceShot={(sinceShot > 60f ? "-" : sinceShot.ToString("F2"))}";
            if (mw != "" && ToMelee(server, player, target, now, mw)) return bi;
        }
        // design-2c 6: the line shut 3 s and the enemy not 1 tile nearer — a cell to shoot from, within 4 steps
        if (safeCombat) _shSeeking = false;
        var seek = safeCombat ? false : LineSeek(server, player, sense, target, line, keepMin, now);
        var aim = target.Pos.xz - sense.Me.xz;
        var bin = new CombatBodyIn
        {
            Now = now, MeX = sense.Me.x, MeY = sense.Me.z, HasTarget = true, FoeX = target.Pos.x, FoeY = target.Pos.z,
            Foe = AICombatSense.ReadOf(target, sense, now), Zone = target.Zone, TargetsMe = target.TargetsMe,
            SwingLen = P.ShotLen, ShotLeft = Math.Max(cdLeft, swingRest), HandReady = handReady, Ground = GroundNow(server, player, sense, now), NoStrike = _st.FleeRetry || _st.FleePending(now), NoApproach = _st.HoldNoStrike || safeCombat,
            Ranged = true, LineOpen = line.Open, ShootMax = _st.Fire.Max(P),
            FoeReach = target.Kind != null ? target.Kind.Reach : -1f, FoeChase = target.Kind != null && target.Kind.Chase > 0f ? target.Kind.Chase : P.FoeChaseFallback,
            ApproachFar = Shooter(target) || (_st.BaseFight && _st.RangedWhy != "unreachable"), MinShotTiles = first ? AICombatFire.FirstShotMin(chase, reach, P) : 0f, KeepMin = keepMin,   // ⑦r keeps its range (2~15): walked in to ShootMax, obliquely (RangeOver)
            RecoilBlocked = !AICombatFire.RecoilClear(GroundNow(server, player, sense, now), sense.Me.x, sense.Me.z, aim.x, aim.y, _st.RangedRecoil, P),
        };
        var o = AICombatBody.Step(bin, _body, P);
        _st.Dodging = o.State == CombatBodyState.Dodge;
        // design-2c 5.3: cornered keeping off a slow enemy — the melee weapon if any (or flee when in ranged one-hit kite mode)
        if (o.Cornered)
        {
            if (_st.RangedKiteOnly)
            {
                if (TryKiteBreakLeave(server, player, sense, target, "원거리 카이팅 궁지", weaponLost: false, now, out var cornerOut))
                    return cornerOut;
            }
            else if ((_st.MeleeSlot >= 0 || AllowBareHand(target)) && ToMelee(server, player, target, now, "cornered")) return bi;
        }
        // design-2c 6: walking to the cell the line opens from (a dodge comes first; no shot on the way — the line is shut)
        if (seek && o.State != CombatBodyState.Dodge) { var to = new float2(_shSeekX, _shSeekY) - sense.Me.xz; o.MoveX = to.x; o.MoveY = to.y; o.Primary = false; o.State = CombatBodyState.Approach; o.ShotWhy = "lineseek"; }
        if (_st.FleeRetry) AICombatScript.RetryKeepOut(ref o, sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, AICombatScript.RetryKeepZone(target.Zone, target.Kind != null ? target.Kind.RangeMax : 0f, target.Blocked, P), P);
        RangeOver(server, player, now, sense, target, ref o, _st.FleeRetry ? "retry" : _st.HoldNoStrike ? "hold" : "fight");
        ShotWatch(server, player, now, sense, target, start, handReady, line, o);
        string why = o.ShotWhy ?? "";
        if (o.State != _shSaid || why != _shWhySaid && now - _shBodyAt >= 0.5f)
        {
            if (o.State != _shSaid) { _turn = 0; StopWalk(); ClearWalkFlags(); }
            _shSaid = o.State; _shWhySaid = why; _shBodyAt = now; _st.Stance = "싸움(원거리): " + o.State;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT body fight=#{_st.FightN} ranged state={o.State} shot={(why == "" ? "go" : why)} dist={target.Dist:F2} foePhase={target.Phase} next={o.NextTell:F3}s({o.NextSrc}) lead={o.Lead:F3} gate={o.Gate:F3} cd={cdLeft:F2} line={(line.Open ? (line.Wide ? "wide" : "open") : "shut:" + line.Why)}{(o.State == CombatBodyState.Dodge ? $" dodgeAlt={AICombatScript.AltTurnsDeg[o.DodgeAlt]:F0}°" : "")} targetsMe={(target.TargetsMe ? 1 : 0)} hp={sense.Hp} foeHp={target.Hp}");
        }
        _lastOut = o;
        bi.face = math.lengthsq(new float2(o.FaceX, o.FaceY)) > 1e-6f ? new float2(o.FaceX, o.FaceY) : bi.face;
        bi.primary = o.Primary && !eat.Active;
        if (now == _shSwapAt) bi.primary = false;   // R2 검수 S1: the frame of the sword → bow change lets go (held, the sword swings once more or the bow fires at once)
        Aim(ref bi, sense, target);
        bi.secondary = eat.Active && eat.Secondary;
        var want = new float2(o.MoveX, o.MoveY);
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, target, now,
            o.State == CombatBodyState.Dodge || _rLast.Dodging, ref want, ref bi.primary);
        if (math.lengthsq(want) > 1e-6f) bi.move = Walk(server, player, sense, want, now, avoidHazard: !floorEsc); else StopWalk();
        GuardFinalRangeHold(sense, target, o.State == CombatBodyState.Dodge, ref bi.move);
        return bi;
    }

    // design-2c 6: the line shut LineWaitSeconds with the enemy not LineSeekGain nearer → a cell within LineSeekSteps the line opens from
    // (AICombatFire.FindLineSpot); walked to (arrived 0.4, given up after LineSeekSeconds), LineSeekMax a fight. true: walking to it
    private bool LineSeek(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, in FireLineOut line, float keepMin, float now)
    {
        var P = CombatScriptParams.Default;
        if (_shSeeking)
        {
            float left = math.distance(sense.Me.xz, new float2(_shSeekX, _shSeekY));
            if (line.Open || left <= 0.4f) { _shSeeking = false; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT lineseek fight=#{_st.FightN} {(line.Open ? "open" : "arrived")} at=({sense.Me.x:F1},{sense.Me.z:F1}) after {now - _shSeekAt:F1}s line={(line.Open ? "open" : "shut:" + line.Why)}"); _shShutSince = line.Open ? -1f : now; _shShutDist = target.Dist; return false; }
            if (now - _shSeekAt >= P.LineSeekSeconds) { _shSeeking = false; _shShutSince = now; _shShutDist = target.Dist; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT lineseek giveup fight=#{_st.FightN} why=time {P.LineSeekSeconds:F0}s left={left:F1} seeks={_shSeeks}"); return false; }
            return true;
        }
        if (line.Open) { _shShutSince = -1f; return false; }
        if (_shShutSince < 0f) { _shShutSince = now; _shShutDist = target.Dist; return false; }
        if (target.Dist < _shShutDist - P.LineSeekGain) { _shShutSince = now; _shShutDist = target.Dist; return false; }   // it comes: the line opens by itself
        if (now - _shShutSince < P.LineWaitSeconds || _shSeeks >= P.LineSeekMax) return false;
        _shSeeks++; _shShutSince = now; _shShutDist = target.Dist;
        var mem = _st.Fire;
        bool found = AICombatFire.FindLineSpot(GroundNow(server, player, sense, now), sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, target.Zone, keepMin, _st.Fire.Max(P),
            (x, y) => FireLineFrom(server, player, sense, target, mem, now, x, y).Open, P, out int sx, out int sy, out int steps);
        if (!found) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT lineseek giveup fight=#{_st.FightN} why=none (no cell within {P.LineSeekSteps} steps) line=shut:{line.Why} d={target.Dist:F1} seeks={_shSeeks}"); return false; }
        _shSeeking = true; _shSeekAt = now; _shSeekX = sx; _shSeekY = sy;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT lineseek fight=#{_st.FightN} pick=({sx},{sy}) steps={steps} from=({sense.Me.x:F1},{sense.Me.z:F1}) d={target.Dist:F1} block={line.Why} seeks={_shSeeks} (design-2c 6)");
        return true;
    }

    // R1 실기 결함 4: the free run behind me, away from the aim at the target (the recoil's way), on the walk map
    private float BackRun(AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        if (target == null || !sense.Ground.Built) return -1f;
        var aim = target.Pos.xz - sense.Me.xz; float l = math.length(aim); if (l < 1e-4f) return -1f;
        return sense.Ground.FreeRun(sense.Me.x, sense.Me.z, -aim.x / l, -aim.y / l, 3f);
    }

    // R0 (the probe's aim, measured): a shot aims at the target's place NOW (no lead) — the aim point and the facing toward it
    private static void Aim(ref BodyInput bi, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        if (!bi.primary || target == null) return;
        bi.face = math.normalizesafe(target.Pos.xz - sense.Me.xz, bi.face); bi.aim = true; bi.hasPoint = true; bi.point = target.Pos.xz;
    }

    // a jump kind with the ranged weapon (3.3 J '원거리만(R1 뒤): 원거리 + 착지 회피'): the landing dodged (the jump body's DodgeOnly — the same
    // dodge as the flight's), a shot only while its air is more than StopBeforeAir away; my walk too slow for the dodge (KeepAway): back off
    // to its keep-out before a wind-up starts, no shot meanwhile
    private BodyInput ShootJump(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool handReady, bool hurt, in FireLineOut line, uint start, BodyInput bi)
    {
        var P = CombatScriptParams.Default;
        var J = JumpOf(target);
        var o = AICombatJump.Step(JumpIn(server, player, now, sense, target, false, 0f, true, true), _jm, J);
        JumpLines(o, now, sense, target, J, hurt);
        // 원거리 R2 (4.4 · design-2c 5.3): a jump kind is slow (1.5 tiles/s) — the band: inside its start range + 1 walk away (cornered: melee if any)
        float jkeep = _st.RangedWhy == "unreachable" ? 0f : AICombatFire.KeepMin(true, false, 0f, J.Range, P);
        bool band = !o.Dodging && jkeep > 0f && target.Dist < jkeep;
        if (band && sense.Ground.Built)
        {
            var away = math.normalizesafe(sense.Me.xz - target.Pos.xz, new float2(1f, 0f));
            AICombatBody.PickDodge(sense.Ground, sense.Me.x, sense.Me.z, away.x, away.y, P.CornerRun, out float kx, out float ky, out _);
            if (sense.Ground.FreeRun(sense.Me.x, sense.Me.z, kx, ky, P.CornerRun + 0.25f) < P.CornerRun - 1e-3f)
            {
                if (_st.RangedKiteOnly)
                {
                    if (TryKiteBreakLeave(server, player, sense, target, "원거리 카이팅(점프) 궁지", weaponLost: false, now, out var jCornerOut))
                        return jCornerOut;
                }
                else if ((_st.MeleeSlot >= 0 || AllowBareHand(target)) && ToMelee(server, player, target, now, "cornered")) return bi;
            }
        }
        bool keep = !o.Dodging && (!o.CanClear && target.Dist < J.KeepOut || band);
        string why = o.Dodging ? "dodge" : keep ? "keepAway" : _st.FleeRetry ? "hold" : !AICombatFire.JumpShotOk(target.JumpPhase, target.JumpLeft, J) ? "jumpStop" : !line.Open ? "line" : target.Dist > _st.Fire.Max(P) ? "far" : !handReady ? "hand" : "";
        var bo = new CombatBodyOut { State = why == "" ? CombatBodyState.Strike : o.Dodging ? CombatBodyState.Dodge : CombatBodyState.Bait, Primary = why == "", ShotWhy = why, NextTell = target.JumpLeft, NextSrc = "jump:" + target.JumpPhase };
        ShotWatch(server, player, now, sense, target, start, handReady, line, bo);
        if (why != _shWhySaid && (now - _shBodyAt >= 0.5f || why == "dodge")) { _shWhySaid = why; _shBodyAt = now; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT body fight=#{_st.FightN} ranged jump shot={(why == "" ? "go" : why)} dist={target.Dist:F2} phase={target.JumpPhase} windupLeft={target.JumpLeft:F2} canClear={(o.CanClear ? 1 : 0)} line={(line.Open ? "open" : "shut:" + line.Why)} hp={sense.Hp} foeHp={target.Hp}"); }
        bi.primary = why == "" && !eat.Active;
        Aim(ref bi, sense, target);
        bi.secondary = eat.Active && eat.Secondary;
        bool approach = _st.BaseFight && _st.RangedWhy != "unreachable" && (why == "far" || (why == "line" && target.Dist > _st.Fire.Max(P)));
        var want = o.Dodging ? new float2(o.MoveX, o.MoveY) : keep ? sense.Me.xz - target.Pos.xz : approach ? target.Pos.xz - sense.Me.xz : float2.zero;
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, target, now,
            o.Dodging || _rLast.Dodging, ref want, ref bi.primary);
        if (math.lengthsq(want) > 1e-6f) { bi.move = Walk(server, player, sense, want, now, o.Dodging ? 3 : 5, avoidHazard: !floorEsc); if (o.Dodging && math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move; }
        else StopWalk();
        ApplyLiveRangeOverFinal(server, player, sense, target, now, "shoot-jump", o.Dodging, ref bi);
        SlowCellLine(sense, now, math.lengthsq(bi.move) > 1e-6f);
        return bi;
    }
}
