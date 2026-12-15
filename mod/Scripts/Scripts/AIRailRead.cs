// 레일 보호 (조각 R, design-s4.md 14.2): the game side of Core/AIRail — is there a rail layer on a cell. Every layer of the
// cell is read (AITileReader.Read with a layer list), not only the top one: a rail under another layer counts too.
// SwingOk (14.3 6번): the body's one place where a primary press goes out (AIBody.Emit) holds back a swing whose hit can
// land on a rail cell when the hand is no weapon / pickaxe (bare hands, a block, food …: they take the rail away).
using System;
using System.Collections.Generic;
using Pug.UnityExtensions;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIRailRead
{
    // the Core value against the game's enum, once (14.2: a different value is logged and the game's value is used)
    private static bool _checked;
    private static void Check()
    {
        if (_checked) return;
        _checked = true;
        string differs = AIRail.UseGameValue((int)TileType.rail);
        if (differs != null) AIPlayerSpikeMod.Log(differs);
    }

    [ThreadStatic] private static List<TileCD> _scratch;

    // `scratch` is cleared and holds the cell's layers afterwards (the caller's list, no new List per cell)
    public static bool At(AITileReader tr, int2 p, List<TileCD> scratch)
    {
        if (tr == null || !tr.Ok) return false;
        Check();
        scratch.Clear();
        tr.Read(p, out _, scratch);
        for (int i = 0; i < scratch.Count; i++) if (AIRail.IsRailType((int)scratch[i].tileType)) return true;
        return false;
    }

    public static bool At(AITileReader tr, int2 p) => At(tr, p, _scratch ?? (_scratch = new List<TileCD>()));

    // ---- swings

    // the hand's type for AIRail.SwingSafe ("" = bare hands) and whether it is broken
    private static void Hand(EntityManager em, Entity player, int slot, out string type, out bool broken, out string what)
    {
        type = ""; broken = false; what = "맨손";
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot < 0 || slot >= buf.Length || buf[slot].objectID == ObjectID.None) return;
        ObjectInfo info = PugDatabase.GetObjectInfo(buf[slot].objectID, buf[slot].variation);
        type = info != null ? info.objectType.ToString() : "?";
        broken = PlayerController.ItemIsBroken(buf[slot].objectData);
        what = buf[slot].objectID.ToString() + (broken ? "(부서짐)" : "");
    }

    private static bool InFight() => AIBody.Current is CombatScriptSkill || AIBrain.InCombatNow || AIBrain.CombatModeOn;

    private static readonly Dictionary<Entity, (string line, float at)> _lastLog = new Dictionary<Entity, (string, float)>();
    private static readonly Dictionary<Entity, AIRail.Hold> _holds = new Dictionary<Entity, AIRail.Hold>();
    private static AIRail.Hold HoldOf(Entity player) { if (!_holds.TryGetValue(player, out var h)) _holds[player] = h = new AIRail.Hold(); return h; }

    // 검수 H2 / 재검수 3: enemies that can shield a swing, within reach of the AI, as points: alive, not destroyed, not
    // cattle, not immune to damage (ImmuneToDamageCD Immune — burrowed / invulnerable). The query is the kept one
    // (AIReadQuery, made once per world); read only when a hit point's cell holds a rail (AIRail.RailHit).
    private static List<float2> EnemiesNear(World server, float3 me)
    {
        var em = server.EntityManager;
        var res = new List<float2>();
        using (var ents = AIReadQuery<EnemyCD>.Of(server).ToEntityArray(Unity.Collections.Allocator.Temp))
            foreach (var e in ents)
            {
                if (!em.HasComponent<HealthCD>(e) || !em.HasComponent<LocalTransform>(e)) continue;
                if (em.GetComponentData<HealthCD>(e).health <= 0 || em.HasComponent<CattleCD>(e)) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (em.HasComponent<ImmuneToDamageCD>(e) && em.GetComponentData<ImmuneToDamageCD>(e).Value == ImmuneToDamageState.Immune) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(p.xz, me.xz) <= 2.5f) res.Add(p.xz);
            }
        return res;
    }

    // false = do not send this primary press. Only read when a press goes out with a hand that is not safe (bare hands,
    // a block …): the slot sent now and the item the game holds now are both looked at (a slot change may not be shown yet).
    // A press at an aimed point (bi.hasPoint: the farm's water can / seeder (AIFarm), the place press (AIPlace), a
    // distance / charged weapon) and an instrument (AIRail.SwingJudgedElsewhere) are not judged here.
    // A held press is counted per skill run (AIRail.Hold); HoldEnd ends the run after AIRail.RailHoldSeconds (검수 M4).
    public static bool SwingOk(World server, Entity player, BodyInput bi, ClientInput ci, int slot, float2 face, float now)
    {
        try
        {
            if (!bi.primary || bi.hasPoint) return true;
            int run = AIBody.Current != null ? AIBody.Current.Run : -1;
            string held = HeldReason(server, player, bi, ci, slot, face, now, out string heldShape, out string heldTarget);
            if (held == null) { HoldOf(player).Sent(run); return true; }
            HoldOf(player).Held(run, now, held, heldShape, heldTarget);
            if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running) AIBody.Current.ObserveRail(held);
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("rail: swing check failed", e); return true; }
    }

    // the rail reason when the press is held back, else null (the press goes out)
    private static string HeldReason(World server, Entity player, BodyInput bi, ClientInput ci, int slot, float2 face, float now, out string shape, out string target)
    {
        shape = null; target = null;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return null;
        Hand(em, player, slot, out string type, out bool broken, out string what);
        if (AIRail.SwingJudgedElsewhere(type)) return null;
        bool safe = AIRail.SwingSafe(type, broken);
        string riskType = type; bool riskBroken = broken;
        if (safe && em.HasComponent<EquippedObjectCD>(player))
        {
            var eq = em.GetComponentData<EquippedObjectCD>(player);
            if (eq.equippedSlotIndex != slot)
            {
                Hand(em, player, eq.equippedSlotIndex, out string t2, out bool b2, out string w2);
                if (!AIRail.SwingSafe(t2, b2) && !AIRail.SwingJudgedElsewhere(t2)) { safe = false; what = w2 + "(지금 든 것)"; riskType = t2; riskBroken = b2; }
            }
        }
        if (safe) return null;
        float3 p = em.GetComponentData<LocalTransform>(player).Position;
        Vector3 f = ci.facingDirection.vec3;
        Vector3 sf = em.HasComponent<AnimationOrientationCD>(player) ? em.GetComponentData<AnimationOrientationCD>(player).facingDirection.vec3 : f;
        var points = AIRail.SwingPoints(p.x, p.z, face.x, face.y, bi.aim, f.x, f.z, sf.x, sf.z);
        var tr = new AITileReader(server);
        List<float2> enemies = null;   // read only when a hit point's cell holds a rail (RailHit asks the rail first)
        bool EnemyNear(float x, float y)
        {
            if (enemies == null) enemies = EnemiesNear(server, p);
            foreach (var e in enemies) if (AIRail.EnemyShields(p.x, p.z, x, y, e.x, e.y)) return true;
            return false;
        }
        var rail = AIRail.RailHit(points, AIRail.SwingSpread(riskType), c => At(tr, new int2(c.x, c.y)), EnemyNear, AIRail.EnemyBlocksTileHit(riskType, riskBroken));
        bool fight = InFight();
        var v = AIRail.Judge(false, rail.HasValue, fight);
        if (v == AIRail.SwingVerdict.Swing) return null;
        string skill = AIBody.Current != null ? AIBody.Current.Name : "-";
        string line = v == AIRail.SwingVerdict.LogOnly
            ? $"COMBAT swing at rail tile ({rail.Value.x},{rail.Value.y}) hand {what} skill {skill} — swung (log only: AIRail.CombatSwingBlocks is false)"
            : $"RAIL swing held: ({rail.Value.x},{rail.Value.y}) is rail, hand {what} (no weapon / pickaxe takes the rail away) skill {skill}{(fight ? " (fight)" : "")}";
        if (!_lastLog.TryGetValue(player, out var last) || last.line != line || now - last.at > 2f) { _lastLog[player] = (line, now); AIPlayerSpikeMod.Log(line); }
        if (v == AIRail.SwingVerdict.LogOnly) return null;
        shape = AIRail.Refuse($"(#,#)가 레일 칸이라 {what}(으)로 치지 않음 — 무기·캐는 도구가 아닌 손으로 치면 레일이 떨어짐; 다른 자리에서 치거나 무기·캐는 도구를 들어야 함");
        target = $"({rail.Value.x},{rail.Value.y})";
        return AIRail.Refuse($"({rail.Value.x},{rail.Value.y})가 레일 칸이라 {what}(으)로 치지 않음 — 무기·캐는 도구가 아닌 손으로 치면 레일이 떨어짐; 다른 자리에서 치거나 무기·캐는 도구를 들어야 함");
    }

    [ThreadStatic] internal static string LastHoldEndShape, LastHoldEndTarget;

    public static string HoldEnd(Entity player, AISkill s, float now)
    {
        LastHoldEndShape = null; LastHoldEndTarget = null;
        if (s == null || !AIRail.EndsOnHold(InFight()) || !_holds.TryGetValue(player, out var h)) return null;
        if (!h.TryTooLong(s.Run, now, out string r, out string rShape, out string rTarget)) return null;
        string end = r + $" ({AIFmt.F(AIRail.RailHoldSeconds, 0)}초 동안 막혀 그만둠)";
        LastHoldEndShape = rShape + " (#초 동안 막혀 그만둠)";
        LastHoldEndTarget = rTarget;
        AIPlayerSpikeMod.Log($"RAIL hold end: skill {s.Name} run {s.Run}: {end}");
        h.Sent(s.Run);
        return end;
    }

    public static string HeldRecently(Entity player, float now)
    {
        var s = AIBody.Current;
        return s != null && _holds.TryGetValue(player, out var h) ? h.Recent(s.Run, now) : null;
    }

    public static string PeekHeldShape(Entity player, float now)
    {
        var s = AIBody.Current;
        return s != null && _holds.TryGetValue(player, out var h) && h.TryRecent(s.Run, now, out _, out string rShape, out _) ? rShape : null;
    }

    public static string PeekHeldTarget(Entity player, float now)
    {
        var s = AIBody.Current;
        return s != null && _holds.TryGetValue(player, out var h) && h.TryRecent(s.Run, now, out _, out _, out string rTarget) ? rTarget : null;
    }
}
