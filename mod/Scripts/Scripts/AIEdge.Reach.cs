// AIEdge.Reach — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.Text;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIEdge
{
    public const int ReachRange = 24;   // the walk grid around the AI: (2*24+1)^2 tiles (enemies in view are well inside)

    // ------------------------------------------------------------------ reach

    // 실측결함수정3 N4/N6: the own door tiles as the AI knows them now — in view, where an own door stands; out of view, the
    // remembered doors except one whose tile was seen open at the last look (it fell). A remembered door that fell in
    // view is ground (a stand, a way) — it was still read as a door (the place grid's "no stand" / door step).
    public static HashSet<int2> OwnDoorTilesNow(World server, float3 me, int2 c, int r)
    {
        var s = S; var res = new HashSet<int2>();
        if (s.doors.Count == 0) return res;
        var doors = AIDoorFacts.InWindowLastByTile(server, c, r);
        foreach (var t in s.doors.Keys)
        {
            if (math.abs(t.x - c.x) > r || math.abs(t.y - c.y) > r) continue;
            if (AIBaseGuard.OwnDoorStands(AIVision.CanSee(me, (float2)t), doors.ContainsKey(t), s.edgeSeen.Last(t.x, t.y))) res.Add(t);
        }
        return res;
    }

    // The walk grid around the AI: known = in view or seen before (the AI's memory); own closed doors (edge doors and my
    // doors) are doors (the AI opens them, enemies do not); fences and water are low (fliers cross them); objects in view block.
    // cells: the arrays the grid is written in (every cell again).
    private static GuardGrid GuardGridAround(World server, Entity player, int2 c, ReachCells cells)
    {
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var doors = AIDoorFacts.InWindowFactsLastByTile(server, c, ReachRange);
        // 검수 F3: large objects seen before are the reach map's memory layer (AIBaseGuard.Reach), not read into the tiles here
        int n = 2 * ReachRange + 1;
        var g = GuardGrid.Make(c.x - ReachRange, c.y - ReachRange, n, GuardCell.Unknown, ReachCells.Of(ref cells.read, n * n));
        g.view = ReachCells.Of(ref cells.view, n * n);   // 재실측 N-b: out of view, the remembered base edge is what memory says (AIBaseGuard.Reach)
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; y++)
            {
                int2 t = new int2(g.loX + x, g.loY + y);
                int i = x * n + y;
                bool inView = AIVision.CanSee(me, (float2)t);
                g.view[i] = inView;
                if (!(inView || AITravel.Known(t))) continue;   // unknown
                // 재검수 R4: someone else's closed door is a door; 실측결함수정3 N4: out of view an own door is the last look
                // (one that fell unseen is still the door; a door seen gone is open: the memory layer, AIBaseGuard.Reach).
                // 내문-판정 결함 1·2: own = edge doors and my doors alike (IsWalkDoorTile) — a closed my door is the AI's
                // door, not someone else's, and one that fell out of view is still the door
                bool doorThere = doors.TryGetValue(t, out var dv);
                bool own = IsWalkDoorTile(t);
                // 호스트 문 모든 걸음 (사용자 결정 B): a team door / a host door the AI's walk passes (AIEdge pass judgement) is a door the AI opens (OwnDoor) — enemies still do not
                var dc = AIBaseGuard.DoorCell(inView, doorThere, doorThere && dv.IsOpen, own, S.edgeSeen.Last(t.x, t.y), !own && doorThere && PassDoorTile(t));   // 32-검수 L1: with the last look
                if (dc.HasValue && dc.Value == GuardCell.OwnDoor && !own) (g.otherDoor ?? (g.otherDoor = ReachCells.Cleared(ref cells.otherDoor, n * n)))[i] = true;   // 검수 1 하2: words only ("문", not "내 문")
                if (dc.HasValue) { g.cell[i] = dc.Value; continue; }
                var top = tr.Top(t);
                bool low = top.tileType == TileType.fence || top.tileType == TileType.water && !AIPlaceSpot.IsLava(tr, t);
                bool ob = blocked.Contains(t);
                g.cell[i] = AIBaseGuard.CellOf(!low && tr.Walkable(t), ob, low);
            }
        return g;
    }

    // the reach map from the AI's tile (kept 0.4 s while the AI stays on the same tile); live-run fix 1: with a plan the
    // remembered base (its unseen tiles, no window-border way out of it); fix 2: from the tile the AI stands on
    public static ReachMap ReachNow(World server, Entity player)
    {
        var s = S;
        float now = Time.realtimeSinceStartup;
        int2 me = StandTile(server, AIBody.Pos(server, player));
        if (s.reach != null && math.all(s.reachAt == me) && now - s.reachTime < 0.4f && now >= s.reachTime) return s.reach;
        var cells = s.reachBefore?.cells ?? new ReachCells(); s.reachBefore = null;   // taken: a build that throws, or one inside this one, leaves no half-written map
        var g = GuardGridAround(server, player, me, cells);
        // 재검수 R5: the last looks of the edge tiles in view are noted in one place, the breach scan; the reach map reads them
        if (s.planSet) { try { BreachesNow(server, player, out _); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: breach scan for the reach map failed", e); } }
        var made = AIBaseGuard.Reach(g, (me.x, me.y), MemoryNow(), AIObjects.BigSeen(player), cells);
        s.reachBefore = s.reach; s.reach = made; s.reachAt = me; s.reachTime = now;
        return s.reach;
    }

    public static bool ReachDoorAlt(World server, Entity player, int2 enemyTile, out int steps, out int2 door)
    {
        steps = -1; door = default;
        var m = ReachNow(server, player);
        if (!AIBaseGuard.ReachDoorAlt(m, (enemyTile.x, enemyTile.y), out steps, out var d)) return false;
        door = new int2(d.x, d.y);
        return true;
    }

    // the remembered base for the reach map (null without a plan)
    private static BaseMemory MemoryNow()
    {
        var s = S;
        var shape = ShapeCached();
        if (shape == null) return null;
        var w = new List<(int x, int y)>(); foreach (var t in s.walls.Keys) w.Add((t.x, t.y));
        var d = new List<(int x, int y)>(); foreach (var t in s.doors.Keys) d.Add((t.x, t.y));
        return new BaseMemory(shape, w, d, s.edgeSeen);   // 검수 F2: with the last look of each edge tile
    }

    // shut doors (any owner) within r tiles (Chebyshev) of c: no tile to stand on (재실측 결함 2, N-c)
    public static HashSet<int2> ShutDoorsNear(World server, int2 c, int r)
    {
        var res = new HashSet<int2>();
        foreach (var kv in AIDoorFacts.InWindowFactsLastByTile(server, c, r)) if (!kv.Value.IsOpen) res.Add(kv.Key);
        return res;
    }

    // Live-run fix 2 (사실 2): the tile the AI stands on — a shut door is no tile to stand on (pressed against one, the
    // rounded position is the door tile), so the nearest tile it can stand on (AIBaseGuard.StandTile). 재실측 결함 2:
    // the one "where the AI stands" of every skill and walk plan (AIWalkStep plans from it through
    // AIBaseGuard.PlanFrom); an enemy pressed against a shut door is read the same way (its side of the door)
    // 검수 S2: the one rule for a tile to stand on next to a target (mine, harvest, root): walkable, no shut door (anyone's;
    // 재실측 N-c) and no object on it (BlockedInView; a pot next to a field, an object against a wall). Each skill keeps
    // which neighbours it looks at and how it orders them.
    public static bool StandOk(AITileReader tr, int2 n, HashSet<int2> blocked, HashSet<int2> shut)
        => tr.Walkable(n) && (shut == null || !shut.Contains(n)) && (blocked == null || !blocked.Contains(n));

    // 검수 F8: the one reading of an enemy's tile — the facts (KillFacts, Threat: the touch rule), the attack option's
    // tile and the attack's walk target (an enemy pressed on the far side of a shut door is on its side, not on the door
    // tile: a walk to the door tile "arrived" from inside and stood there for 45 s)
    public static int2 EnemyTile(World server, float3 pos) => StandTile(server, pos);

    public static int2 StandTile(World server, float3 pos)
    {
        int2 t = AIBody.TileOf(pos);
        var doors = AIDoorFacts.InWindowFactsLastByTile(server, t, 1);
        bool Shut(int2 u) => doors.TryGetValue(u, out var dv) && !dv.IsOpen;
        if (!Shut(t)) return t;
        var tr = new AITileReader(server);
        var r = AIBaseGuard.StandTile(pos.x, pos.z, u => { var v = new int2(u.x, u.y); return !Shut(v) && tr.Walkable(v); });
        return new int2(r.x, r.y);
    }

    // review F1: how the enemy gets at the AI besides walking — flier by name (estimate), ranged / jump attack by its
    // components (the enemy data the knowledge dump reads, AIKnowledge)
    public static EnemyMove MoveOf(World server, Entity e, ObjectID id)
    {
        var m = AIBaseGuard.IsFlier(id.ToString()) ? EnemyMove.Fly : EnemyMove.Walk;
        var em = server.EntityManager;
        if (e != Entity.Null && em.Exists(e))
        {
            if (em.HasComponent<RangeAttackStateCD>(e) || em.HasComponent<BeamAttackStateCD>(e) || em.HasComponent<ShootMortarProjectileStateCD>(e)) m |= EnemyMove.Ranged;
            if (em.HasComponent<JumpAttackStateCD>(e)) m |= EnemyMove.Jump;
        }
        return m;
    }

    public static EnemyReach ReachOf(World server, Entity player, int2 t, ObjectID id, Entity e = default)
    {
        var m = ReachNow(server, player);
        if (!m.g.In(t.x, t.y)) return new EnemyReach { kind = ReachKind.Unseen, steps = -1, comes = true, walks = true, flyReach = true };   // outside the grid: unknown
        var r = AIBaseGuard.ReachOf(m, (t.x, t.y), MoveOf(server, e, id));
        r.tileBreak = TileBreakOf(server, e, id);   // 실측결함수정3 N1: the game data first
        r.breaker = AIBaseGuard.IsBreaker(id.ToString(), r.tileBreak);   // 재실측 N-g: hits across a wall / door within HitReach
        return r;
    }

    // 실측결함수정3 N1: an enemy kind's tile damage from the game data, read once per kind (the entity seen, else the kind's
    // prefab): the same components and property keys the game's systems read (AIBaseGuard.TileBreak). Logged once per
    // kind so a live run can check it against what it sees.
    private static readonly Dictionary<ObjectID, TileBreak> _tileBreak = new Dictionary<ObjectID, TileBreak>();
    public static TileBreak TileBreakOf(World server, Entity e, ObjectID id)
    {
        if (_tileBreak.TryGetValue(id, out var tb)) return tb;
        tb = default;
        try
        {
            var em = server.EntityManager;
            Entity src = e != Entity.Null && em.Exists(e) ? e : Entity.Null;
            if (src == Entity.Null)
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
                    if (q.CalculateEntityCount() == 1) src = PugDatabase.GetPrimaryPrefabEntity(id, q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob, 0);
            if (src != Entity.Null && em.HasComponent<ObjectPropertiesCD>(src))
            {
                var pr = em.GetComponentData<ObjectPropertiesCD>(src);
                tb.known = true;
                // a channel the kind does not have is 0 (the game does not run it); a key not read stays null (모름)
                tb.chase = em.HasComponent<DamageObjectStateCD>(src);
                if (!tb.chase) { tb.bump = 0; tb.obj = 0; }
                else
                {
                    if (pr.TryGet<int>(-302465456, out int bump)) tb.bump = bump;
                    if (pr.TryGet<int>(-636725815, out int obj)) tb.obj = obj;   // 합치기 전 수정 C1: what a door (an object) is hit with
                }
                if (!pr.Has(-2072102458)) tb.melee = 0; else if (pr.TryGet<int>(-1854640576, out int melee)) tb.melee = melee;
                if (!(em.HasComponent<ChargeAttackStateCD>(src) && pr.Has(2130508658))) tb.charge = 0; else if (pr.TryGet<int>(1689738466, out int charge)) tb.charge = charge;
            }
        }
        catch (Exception ex) { AIPlayerSpikeMod.Log($"EDGE tile damage {id}: read failed ({ex.GetType().Name})"); tb = default; }
        _tileBreak[id] = tb;
        AIPlayerSpikeMod.Log($"EDGE tile damage {id}: {tb.Log} (game data; breaker={AIBaseGuard.IsBreaker(id.ToString(), tb)})");
        return tb;
    }

    // An enemy that matters for the fight: within range and able to get at the AI (walk, or fly / shoot / jump over
    // fences and water), within hit reach, or any enemy in range while the AI was hurt within 1.5 s (review F1).
    // Remembered for the close-fight set of the same build (CannotCome).
    // Combat entry 2026-11-08 / 2026-11-09 "전투 진입도 맞춰" (user decisions): AIBaseGuard.IsCombatThreat — the enemy noticed
    // this AI: it targets it (TargetsMe) with a known way (seen / remembered tiles) or a hit across, or the AI was hurt and
    // it could be the one hitting (AIFirstStrike.MayHaveHurt). Self-defence, the combat re-decision, the close-fight set,
    // the call's enemy set, the bag menu's danger and the preparation's threat set all read this (through ObserveThreat /
    // LastAssessedCannotCome).
    // comes (전투-동료보호 review G3): whether the enemy can get at this AI — false for one that is a threat only by the guard
    // rule with no known way to this AI (it stays a combat threat for the mode, but not an enemy that comes: the walk
    // options' reference enemy, the preparation's threat set and the other LastAssessedCannotCome readers leave it out)
    public static bool? AssessThreatWithinRange(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, float range)
        => AssessThreatWithinRange(server, player, e, id, pos, dist, range, out _);
    public static bool? AssessThreatWithinRange(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, float range, out bool comes)
        => AssessThreatWithinRange(server, player, e, id, pos, dist, range, out comes, out _);
    // way: the enemy has a way here (EnemyReach.comes) or hits across from within hit reach — the threat history's noWay.
    // An enemy walked past (AIApproachRules.IsPassing) is no threat; a pre-strike enemy (IsPreStrike) is one.
    public static bool? AssessThreatWithinRange(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, float range, out bool comes, out bool way)
    {
        comes = false; way = true;
        // New entries require dist <= range; an enemy that joined the guard fight continues beyond 8 tiles while in view and targeting a mate.
        bool keepingGuard = AIBrain.CombatScriptIsGuarding(e);
        if (dist <= AICombatBoss.BossSenseRange && AICombatBoss.IsSupported((int)id) && AICombatBossRead.IsBossAllowed(server, e, id, pos))
        {
            float nowB = Time.realtimeSinceStartup;
            if (AIApproachRules.IsStuckPassed(e, nowB)) return false;
            bool hurtB = AICombatBossRead.BossHitMeRecently(e, nowB);
            bool targetsMeB = false;
            try { targetsMeB = TargetsMe(server, e, player); } catch { }
            if (AICombatBossRead.CanEnterBossProactive(server, player, e, id, pos, dist, targetsMeB, hurtB))
            {
                comes = true; way = true;
                S.guardOnly.Remove(e);
                var twb = S.threatWhy; if (twb.Count > 64) twb.Clear();
                twb[e] = ($"{id} {AIFmt.F(dist, 1)}칸: 보스전 허용", nowB);
                return true;
            }
            return false;
        }
        float nowA = Time.realtimeSinceStartup;
        bool isBoss = AICombatSense.IsBossEntity(server.EntityManager, e, id);
        bool inBaseFoe = !isBoss && AIWayLayer.Memory.InBase(pos.x, pos.z);
        bool isBaseFoe = !isBoss && AIBrain.CombatScriptIsBaseFoe(e);
        bool baseChase = isBaseFoe && (inBaseFoe || AIBrain.CombatScriptBaseFoeEngaged(e, nowA));
        bool baseBypassRange = baseChase || (inBaseFoe && AIVision.CanSee(AIBody.Pos(server, player), pos.xz));
        if (dist > range && !keepingGuard && !baseBypassRange) return null;
        if (AIApproachRules.IsStuckPassed(e, Time.realtimeSinceStartup)) return false;
        var r = ReachOf(server, player, EnemyTile(server, pos), id, e);   // 재실측: an enemy pressed against a shut door is on its side
        if (dist > range)
        {
            bool mateThreatFar = MateThreatInView(server, player, e, pos, out _);
            if (GuardThreat(server, player, e, id, pos, dist, r)) { comes = AIBaseGuard.GuardComes(r); return true; }
            if (mateThreatFar) return null;
            way = r.comes || dist <= AIBaseGuard.HitReach && AIBaseGuard.HitsAcross(r);
            if (baseChase || (inBaseFoe && way))
            {
                comes = true;
                S.guardOnly.Remove(e);
                var tw = S.threatWhy; if (tw.Count > 64) tw.Clear();
                tw[e] = ($"{id} {AIFmt.F(dist, 1)}칸: 본 기지 안 적 — 무조건 교전", nowA);
                return true;
            }
            return null;
        }
        bool hurt = AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, nowA);   // recheck R1: not a lower max (hunger)
        if (hurt && AIBrain.CombatScriptSuppressesHurt(Time.realtimeSinceStartup)) hurt = false;
        bool mine = false;
        try { mine = TargetsMe(server, e, player); }
        catch (Exception ex)
        {
            // 검수 작은 것 4: once per 30 s with the count since the last line (it is read per enemy every 0.25-0.5 s)
            float tn = Time.realtimeSinceStartup;
            _targetErrors++;
            if (tn >= _targetErrorAt) { _targetErrorAt = tn + 30f; AIPlayerSpikeMod.LogError($"edge: enemy target read failed ({_targetErrors} since the last line; next at most in 30 s)", ex); _targetErrors = 0; }
        }
        way = r.comes || dist <= AIBaseGuard.HitReach && AIBaseGuard.HitsAcross(r);
        bool t = AIBaseGuard.IsCombatThreat(r, dist, range, hurt, mine);
        bool passing = t && AIApproachRules.IsPassing(e), pre = !t && AIApproachRules.IsPreStrike(e);
        if (passing && !inBaseFoe && !baseChase) return false;   // walked past: no threat (and no 'no known way' line)
        if (pre) t = true;
        if (!t && GuardThreat(server, player, e, id, pos, dist, r)) { comes = AIBaseGuard.GuardComes(r); return true; }   // mate-guard threat (entry or active guard maintenance)
        if (!t && !MateThreatInView(server, player, e, pos, out _) && (baseChase || (inBaseFoe && way)))
        {
            comes = true;
            S.guardOnly.Remove(e);
            var tw = S.threatWhy; if (tw.Count > 64) tw.Clear();
            tw[e] = ($"{id} {AIFmt.F(dist, 1)}칸: 본 기지 안 적 — 무조건 교전", nowA);
            return true;
        }
        comes = t;
        if (t) { S.guardOnly.Remove(e); var tw = S.threatWhy; if (tw.Count > 64) tw.Clear(); tw[e] = ($"{id} {AIFmt.F(dist, 1)}칸: {AIBaseGuard.CombatThreatWhy(r, dist, hurt, mine)}", Time.realtimeSinceStartup); }   // N11
        if (pre) S.threatWhy[e] = ($"{id} {AIFmt.F(dist, 1)}칸: " + (AIApproachRules.IsLoopFight(e) ? $"같은 적 때문에 물러나기 {RetreatLoop.LoopMax}번 뒤라 싸움" : $"채집 중 {AIFmt.F(ApproachParams.Default.PreStrikeTiles, 0)}칸 안이라 먼저 침"), Time.realtimeSinceStartup);
        if (!t && r.comes && !_maybeLogged.Contains(e.Index)) { _maybeLogged.Add(e.Index); if (_maybeLogged.Count > 256) _maybeLogged.Clear(); AIPlayerSpikeMod.Log($"EDGE threat {id} {dist:F1}: no combat — {(mine ? "targets this AI but no known way and no hit across" : "has not noticed this AI (not targeting it, not the one hitting it)")}"); }
        return t;
    }
    // The enemy targets the host or an ally now and is in my sight: what turns a mate-guard threat on and what keeps it (a target read
    // that fails counts as no target).
    internal static bool MateThreatInView(World server, Entity player, Entity e, float3 pos, out MateTarget mate)
    {
        mate = MateTarget.None;
        try { mate = TargetsMate(server, e, player); } catch (Exception) { return false; }
        if (mate == MateTarget.None) return false;
        bool inView = AIVision.CanSee(AIBody.Pos(server, player), pos.xz);
        return AIBaseGuard.IsGuardThreat(mate, inView);
    }

    // Checks whether an enemy targeting the host or an ally qualifies for mate-guard entry or maintenance.
    private static bool GuardThreat(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, EnemyReach reach)
    {
        if (!MateThreatInView(server, player, e, pos, out var mate)) return false;
        float now = Time.realtimeSinceStartup;
        bool inBaseGuard = !AICombatSense.IsBossEntity(server.EntityManager, e, id)
            && (AIWayLayer.Memory.InBase(pos.x, pos.z) || AIBrain.CombatScriptIsBaseFoe(e));
        if (!inBaseGuard && AIWayLayer.Memory.InRespawnGrace(now)) return false;
        if (!AIBrain.CombatScriptIsGuarding(e))
        {
            if (AIBrain.CombatScriptGuardBreachCooldowns.IsApproachHeld(AIBrain.EntityKey(e), now))
                return false;
            bool helps = AICombatRules.EvaluateGuardHelp(server, player, e, id, pos, dist, reach, now, AIBrain.CombatScriptRecoveryWait, out var ev);
            helps = AIBrain.CombatScriptApplyGuardRetreatPolicy(server, player, e, id, pos, dist, reach, now, AIBrain.CombatScriptRecoveryWait, helps, ref ev);
            AIBrain.CombatScriptNoteGuardEval(e, helps, ev);
            if (!helps)
            {
                if (inBaseGuard && (ev.Rule == "no-damage" || ev.Why == "맨손 피해 0"))
                    AIApproachRules.MarkStuckPass(e, now, CombatScriptParams.Default.StuckPassSeconds);
                var logKey = (e.Index, ev.Why ?? "");
                if (_guardAvoidLogged.Count > 128) _guardAvoidLogged.Clear();
                if (_guardAvoidLogged.Add(logKey))
                    AIPlayerSpikeMod.Log($"EDGE guard-avoid e={e.Index} {id} {AIFmt.F(dist, 1)}칸: {ev.Why}");
                return false;
            }
        }
        var tw = S.threatWhy; if (tw.Count > 64) tw.Clear();
        tw[e] = ($"{id} {AIFmt.F(dist, 1)}칸: {AIBaseGuard.GuardThreatWhy(mate)}", now);
        if (S.guardOnly.Count > 64) S.guardOnly.Clear();
        S.guardOnly.Add(e);
        return true;
    }
    private static readonly HashSet<int> _maybeLogged = new HashSet<int>();
    private static readonly HashSet<(int, string)> _guardAvoidLogged = new HashSet<(int, string)>();
    private static float _targetErrorAt; private static int _targetErrors;   // 검수 작은 것 4: the target read failure line's rate

    private static bool IsCombatState(StateID state)
    {
        switch (state)
        {
            case StateID.Chase:
            case StateID.MeleeAttack:
            case StateID.MeleeAttackContinuous:
            case StateID.RangeAttack:
            case StateID.JumpAttack:
            case StateID.Charge:
            case StateID.BeamAttack:
            case StateID.RayAttack:
            case StateID.IdleInCombat:
            case StateID.TookDamage:
            case StateID.ShootMortarProjectile:
            case StateID.Enrage:
            case StateID.SlimeBossJump:
            case StateID.SlimeBossTauntJump:
            case StateID.ScarabBossCharge:
            case StateID.ScarabBossSpawnBombScarabs:
            case StateID.SnakeBossMove:
            case StateID.HydraBossBuriedCombat:
            case StateID.GiantCicadaBossSlamArms:
            case StateID.BirdBossSpawnBeams:
            case StateID.BirdBossSpawnStones:
            case StateID.OctopusBossSpawnTentacles:
            case StateID.CoreBossSpawnBeams:
            case StateID.CoreBossSpawnVoid:
                return true;
            default:
                return false;
        }
    }

    private static bool TryResolveTarget(EntityManager em, Entity raw, out Entity resolved)
    {
        resolved = Entity.Null;
        if (raw == Entity.Null) return false;
        var r = AIJumpRead.Resolve(em, raw);
        if (r == Entity.Null || !em.Exists(r)) return false;
        resolved = r;
        return true;
    }

    // Reads the dedicated attack component's target for the active attack state, resolving proxy entities.
    private static bool TryReadAttackStateTarget(EntityManager em, Entity e, StateID state, out Entity target, out bool hadDedicated)
    {
        target = Entity.Null;
        hadDedicated = false;
        switch (state)
        {
            case StateID.SlimeBossJump:
            case StateID.SlimeBossTauntJump:
                if (em.HasComponent<SlimeBossJumpStateCD>(e))
                {
                    hadDedicated = true;
                    return TryResolveTarget(em, em.GetComponentData<SlimeBossJumpStateCD>(e).target, out target);
                }
                return false;
            case StateID.MeleeAttack:
                if (em.HasComponent<MeleeAttackStateCD>(e))
                {
                    hadDedicated = true;
                    return TryResolveTarget(em, em.GetComponentData<MeleeAttackStateCD>(e).aimingAtEntity, out target);
                }
                return false;
            case StateID.MeleeAttackContinuous:
                if (em.HasComponent<MeleeAttackStateCD>(e))
                    return TryResolveTarget(em, em.GetComponentData<MeleeAttackStateCD>(e).aimingAtEntity, out target);
                return false;
            case StateID.RangeAttack:
                {
                    bool hasRange = em.HasComponent<RangeAttackStateCD>(e);
                    bool hasBeam = em.HasComponent<BeamAttackStateCD>(e);
                    if (hasRange || hasBeam) hadDedicated = true;
                    if (hasRange)
                    {
                        var ra = em.GetComponentData<RangeAttackStateCD>(e);
                        if (!ra.isDisabled && TryResolveTarget(em, ra.aimingAtEntity, out target))
                            return true;
                    }
                    if (hasBeam && TryResolveTarget(em, em.GetComponentData<BeamAttackStateCD>(e).targetEntity, out target))
                        return true;
                    return false;
                }
            case StateID.ShootMortarProjectile:
                if (em.HasComponent<ShootMortarProjectileStateCD>(e))
                {
                    hadDedicated = true;
                    return TryResolveTarget(em, em.GetComponentData<ShootMortarProjectileStateCD>(e).aimingAtEntity, out target);
                }
                return false;
            case StateID.JumpAttack:
                if (em.HasComponent<JumpAttackStateCD>(e))
                {
                    hadDedicated = true;
                    return TryResolveTarget(em, em.GetComponentData<JumpAttackStateCD>(e).target, out target);
                }
                return false;
            case StateID.Charge:
                if (em.HasComponent<ChargeAttackStateCD>(e))
                {
                    hadDedicated = true;
                    return TryResolveTarget(em, em.GetComponentData<ChargeAttackStateCD>(e).targetEntity, out target);
                }
                return false;
            default:
                return false;
        }
    }

    // Reads the enemy's current target gated by active StateID (attack state first, then snake movement / chase fallback).
    public static bool TryReadTarget(EntityManager em, Entity e, out Entity target, out StateID state, bool? bossInCombat = null)
    {
        target = Entity.Null;
        state = StateID.Idle;
        if (e == Entity.Null || !em.Exists(e)) return false;

        bool hasState = em.HasComponent<StateInfoCD>(e);
        StateInfoCD si = default;
        if (hasState)
        {
            si = em.GetComponentData<StateInfoCD>(e);
            state = si.currentState;
            if (TryReadAttackStateTarget(em, e, state, out target, out bool hadDedicated))
                return true;
            if (hadDedicated && !bossInCombat.HasValue)
                return false;
        }

        if (em.HasComponent<SnakeMovementStateCD>(e))
        {
            var snake = em.GetComponentData<SnakeMovementStateCD>(e);
            bool snakeAllowed = bossInCombat.HasValue
                || ((em.HasComponent<BossCD>(e) || snake.headRef == e || snake.headRef == Entity.Null)
                    && snake.currentPhase == SnakeMovementPhaseType.COMBAT);
            if (snakeAllowed && TryResolveTarget(em, snake.targetEntity, out target))
                return true;
        }

        if (!hasState) return false;

        if (bossInCombat.HasValue)
        {
            if (state != StateID.Idle && bossInCombat.Value && em.HasComponent<ChaseStateCD>(e))
                return TryResolveTarget(em, em.GetComponentData<ChaseStateCD>(e).targetEntity, out target);
            return false;
        }

        if (IsCombatState(state) || (state == StateID.Idle && IsCombatState(si.previousState)))
        {
            if (em.HasComponent<ChaseStateCD>(e))
                return TryResolveTarget(em, em.GetComponentData<ChaseStateCD>(e).targetEntity, out target);
        }
        return false;
    }

    // Allocation-free boss targeting check preserving SnakeMovementStateCD and ChaseStateCD fallbacks while in combat.
    public static bool BossTargetsEntity(EntityManager em, Entity boss, Entity target, bool bossInCombat)
    {
        if (boss == Entity.Null || target == Entity.Null || !em.Exists(boss)) return false;
        if (TryReadTarget(em, boss, out var active, out var curState, bossInCombat) && active == target)
            return true;
        if (em.HasComponent<SnakeMovementStateCD>(boss)
            && TryResolveTarget(em, em.GetComponentData<SnakeMovementStateCD>(boss).targetEntity, out var snakeTarget)
            && snakeTarget == target)
            return true;
        if (curState != StateID.Idle && bossInCombat && em.HasComponent<ChaseStateCD>(boss)
            && TryResolveTarget(em, em.GetComponentData<ChaseStateCD>(boss).targetEntity, out var chaseTarget)
            && chaseTarget == target)
            return true;
        return false;
    }

    public static bool IsRangedAttackState(EntityManager em, Entity e, StateID state)
    {
        if (state == StateID.ShootMortarProjectile) return true;
        if (state == StateID.RangeAttack && e != Entity.Null && em.Exists(e))
            return em.HasComponent<RangeAttackStateCD>(e) || em.HasComponent<BeamAttackStateCD>(e);
        return false;
    }

    // Records an open-line ranged threat beyond standard combat range so threat history and ThreatWhyNow stay populated.
    public static void RecordRangedOpenThreat(Entity e, ObjectID id, float dist)
    {
        if (e == Entity.Null) return;
        float now = Time.realtimeSinceStartup;
        S.guardOnly.Remove(e);
        var tw = S.threatWhy;
        if (tw.Count > 64) tw.Clear();
        tw[e] = ($"{id} {AIFmt.F(dist, 1)}칸: 원거리 공격 사선 열림", now);
        S.threatHistory.Record(e, true, true);
    }

    public static bool TargetsMe(World server, Entity e, Entity player)
        => TryReadTarget(server.EntityManager, e, out var t, out _) && t == player;

    public static MateTarget TargetsMate(World server, Entity e, Entity player)
    {
        var em = server.EntityManager;
        if (!TryReadTarget(em, e, out var whom, out _)) return MateTarget.None;
        if (whom == Entity.Null || whom == player || !em.Exists(whom) || !em.HasComponent<PlayerGhost>(whom))
            return MateTarget.None;
        return AIPlayerSpikeMod.IsAiPlayer(whom) ? MateTarget.Ally : MateTarget.Host;
    }

    public static bool ObserveThreat(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, float range)
    {
        using var prof = AIFrameProf.S("threat");   // 3-지연.md
        var assessment = AssessThreatWithinRange(server, player, e, id, pos, dist, range, out bool comes, out bool way);
        if (!assessment.HasValue) return false;
        // review G3: a guard-only threat with no way here does not come; an enemy walked past is not 'cannot come' (it is seen
        // by the close-fight set, the call's enemies and the other readers)
        S.threatHistory.Record(e, assessment.Value && comes || AIApproachRules.IsPassing(e), way);
        return assessment.Value;
    }

    public static bool ObserveAnyThreat(World server, Entity player, List<SeenEnemy> enemies, float range)
    {
        bool any = false;
        foreach (var e in enemies) if (ObserveThreat(server, player, e.entity, e.id, e.pos, e.dist, range)) any = true;
        return any;
    }

    public static bool LastAssessedCannotCome(Entity e) => S.threatHistory.LastAssessedCannotCome(e);
    public static bool LastAssessedNoWay(Entity e) => S.threatHistory.LastAssessedNoWay(e);

    // N11 (재실기 2026-11-09): the enemies assessed a combat threat within the last `within` seconds and why, nearest-in-time
    // first, at most three ("AggressiveSlimeBlob 3.2칸: 나를 노림, 아는 길로 올 수 있음; ..."); "" when none. An enemy dead or gone
    // since its reading is left out (AICombatMode.ThreatWords)
    public static string ThreatWhyNow(float within = 1f)
    {
        float now = Time.realtimeSinceStartup;
        World server = null;
        try { server = Manager.ecs != null ? Manager.ecs.ServerWorld : null; if (server != null && !server.IsCreated) server = null; } catch { server = null; }
        var l = new List<(string why, float at, bool live)>();
        foreach (var kv in S.threatWhy)
        {
            bool inWindow = now - kv.Value.at <= within;
            l.Add((kv.Value.why, kv.Value.at, inWindow && (kv.Key == Entity.Null || !LastAssessedCannotCome(kv.Key) || S.guardOnly.Contains(kv.Key)) && !DeadOrGone(server, kv.Key)));
        }
        return AICombatMode.ThreatWords(l, now, within);
    }
    // the enemy is no longer there or is seen dead (AITargetEnd.How Killed); no world or a failed read: not known dead
    private static bool DeadOrGone(World server, Entity e)
    {
        if (server == null || e == Entity.Null) return false;
        try { var em = server.EntityManager; return !em.Exists(e) || AITargetEnd.How(em, e, 0, out _) == SkillEnd.Killed; }
        catch { return false; }
    }

    // 전투 선택지정비 (agreement 4): the enemies assessed as a combat threat since `since` (the combat mode's foes)
    public static void ThreatEntitiesSince(float since, ICollection<Entity> into)
    {
        foreach (var kv in S.threatWhy) if (kv.Key != Entity.Null && kv.Value.at >= since && !into.Contains(kv.Key)) into.Add(kv.Key);
    }

    // Source-compatible entry points; internal callers name whether they observe or read history.
    public static bool Threat(World server, Entity player, Entity e, ObjectID id, float3 pos, float dist, float range) => ObserveThreat(server, player, e, id, pos, dist, range);
    public static bool AnyThreat(World server, Entity player, List<SeenEnemy> enemies, float range) => ObserveAnyThreat(server, player, enemies, range);
    public static bool CannotCome(Entity e) => LastAssessedCannotCome(e);
}
