// AIActLog — the game side of the interaction record (Core/AIActFact.cs has the record's shape; AIExperience / ExpRecorder write it).
// A failure a skill sees is tied to the goal run open at that moment (Hold) and written when the skill ends (SkillEnded, from
// AIBrain.OnSkillEnded) or, while the skill still runs, just before that run's goal ends or is replaced (FlushRunning, from
// AIExperience.GoalStarting / GoalEnding) — so a failure is never written onto the goal that replaced its own. A failure over a step's
// range (the farm step's empty facts, an area step's end) and a ground the ground fix changed are written at once, a range failure
// once per (run, act, item, where, code). Off while AIPlayers/actlog.off exists (AITestSwitches.ActLog): nothing is held or written.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

// a skill that has failure facts of its own end (a failed start with no tile failure): handed to AIActLog when it ends
public interface IActFacts { void ActEnded(); }

public static class AIActLog
{
    public static bool On => AITestSwitches.ActLog;

    sealed class Held { public World W; public Entity P; public AIActFact Fact; }
    // per character: the held failures and the range failures written for the run open now (Core ActHeldBook)
    static readonly Dictionary<AIAgent, ActHeldBook<Held>> _st = new Dictionary<AIAgent, ActHeldBook<Held>>();
    static ActHeldBook<Held> S { get { var a = AIAgent.Cur; if (a == null) return null; if (!_st.TryGetValue(a, out var s)) _st[a] = s = new ActHeldBook<Held>(); return s; } }

    /// <summary>A failure the skill s sees now: tied to the goal run open now (its key too), written when s ends or before that run ends.</summary>
    public static void Hold(World w, Entity p, AISkill s, AIActFact f)
    {
        if (!On || f == null) return;
        try
        {
            var st = S; if (st == null) return;
            var run = AIExperience.OpenRun(w, p);
            f.Key = run?.key ?? "";
            AIExperience.ActAround(w, p, f);
            st.Hold(s, run?.run, new Held { W = w, P = p, Fact = f });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: hold failed", e); }
    }

    /// <summary>AIBrain.OnSkillEnded: the skill's own end facts, then every failure held for it, written on the run each was tied to.</summary>
    public static void SkillEnded(AISkill s)
    {
        var st = S; if (st == null) return;
        if (!On) { st.Clear(); return; }
        try { (s as IActFacts)?.ActEnded(); } catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: skill end facts failed", e); }
        Write(st.Take(s));
    }

    /// <summary>AIExperience.GoalStarting / GoalEnding: every held failure written now, before the run it was tied to ends.</summary>
    public static void FlushRunning(World w, Entity p)
    {
        var st = S; if (st == null) return;
        if (!On) { st.Clear(); return; }
        Write(st.Take(null));
    }

    static void Write(List<(string run, Held item)> list) { foreach (var h in list) AIExperience.Act(h.item.W, h.item.P, h.run, h.item.Fact); }

    internal static (int id, int x, int y) EffectiveFacilityWay(World w, Entity p, AIGoal goal, (int id, int x, int y) way)
    {
        if (goal != null && (goal.kind == GoalKind.Store || goal.kind == GoalKind.Take || goal.kind == GoalKind.Maintenance)
            && way.id > 0 && AIVision.CanSee(AIBody.Pos(w, p), new float2(way.x, way.y)))
            return default;
        return way;
    }

    internal static void FacilityBlocked(World w, Entity p, AIGoal goal, string why, (int id, int x, int y) way)
        => FacilityBlockedId(w, p, goal, why, way);

    internal static long FacilityBlockedId(World w, Entity p, AIGoal goal, string why, (int id, int x, int y) way)
    {
        try
        {
            if (!On || goal == null || goal.byCode || !goal.whereExplicit || !GoalSource.IsLlm(goal.source)
                || !goal.source.StartsWith("llm:" + AIAgent.Cur.Id + "#", StringComparison.Ordinal)
                || AIExperience.FacilityRun(goal) == null) return -1;
            way = EffectiveFacilityWay(w, p, goal, way);
            string item = goal.item == ObjectID.None ? "" : goal.item.ToString();
            string second = goal.kind == GoalKind.Cook && goal.mode == "put" && !string.IsNullOrEmpty(goal.second)
                && AIBrain.TryItemPublic(AIActFact.ItemName(goal.second), out var id, out _) && id != ObjectID.None ? id.ToString() : "";
            var fact = AIFacilityAct.Failure(goal.kind, goal.mode, item, second, goal.where, why, way);
            if (fact != null && WriteNowId(w, p, fact, once: true, out long actId)) return actId;
            return -1;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: facility access failed", e); return -1; }
    }

    /// <summary>A range failure or a ground fix, written at once on the run open now. once: a range failure is written once per
    /// (run, act, item, where, why_code); false when it was already written for this run.</summary>
    public static bool WriteNow(World w, Entity p, AIActFact f, bool once)
        => WriteNowId(w, p, f, once, out _);

    internal static bool WriteNowId(World w, Entity p, AIActFact f, bool once, out long actId)
    {
        actId = -1;
        if (!On || f == null) return false;
        try
        {
            var st = S; if (st == null) return false;
            var run = AIExperience.OpenRun(w, p);
            f.Key = run?.key ?? "";
            if (once && !st.Once(run?.run, ActHeldBook<Held>.OnceKey(f.Act, f.Item, f.Where, f.WhyCode))) return false;
            actId = AIExperience.Act(w, p, run?.run, f);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: write failed", e); actId = -1; return false; }
    }

    /// <summary>Whether a range failure of (act, item, where, code) was already written for the run open now.</summary>
    public static bool Written(World w, Entity p, string act, string item, string where, string code)
    {
        var st = S; if (st == null) return true;
        return st.Written(AIExperience.OpenRun(w, p)?.run, ActHeldBook<Held>.OnceKey(act, item, where, code));
    }

    /// <summary>An ok tile of the open run, with its ground.</summary>
    public static void Ok(World w, Entity p, string act, string item, string where, int2 t)
    {
        if (!On) return;
        try { AIExperience.ActOk(w, p, act, item, where, t.x, t.y, Ground(w, t)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: ok tile failed", e); }
    }

    /// <summary>A ground the ground fix turned (was -> now): an ok act event (written with or without a goal run) and, with a run open,
    /// an ok tile of farm.groundfix on it.</summary>
    public static void GroundFixed(World w, Entity p, int2 t, string was, string now)
    {
        if (!On) return;
        var f = AIActFact.GroundFix(t.x, t.y, was, now);
        if (f == null) return;
        try
        {
            WriteNow(w, p, f, false);
            AIExperience.ActOk(w, p, "farm.groundfix", "", "", t.x, t.y, now, now);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("actlog: ground fix failed", e); }
    }

    // ---- reads

    /// <summary>The tile's ground by the ground fix's rule: the top layer's tileset when it is ground, dug-up or watered ground; a pit's
    /// ground layer under it; "" otherwise.</summary>
    public static string Ground(World w, int2 t)
    {
        if (w == null || !w.IsCreated) return "";
        var tr = new AITileReader(w);
        var layers = new List<TileCD>(8);
        tr.Read(t, out var c, layers);
        var top = c.Top;
        if (IsGround(top.tileType)) return ((Tileset)top.tileset).ToString();
        if (top.tileType == TileType.pit) foreach (var l in layers) if (IsGround(l.tileType)) return ((Tileset)l.tileset).ToString();
        return "";
    }
    static bool IsGround(TileType k) => k == TileType.ground || k == TileType.dugUpGround || k == TileType.wateredGround;

    /// <summary>A farm tile's state on the fact: its ground, dug, watered, the crop on it ("" none), and a named seed's grounds.</summary>
    public static void TileState(World w, Entity p, float3 me, int2 t, AIActFact f, ObjectID seed)
    {
        if (w == null || !w.IsCreated) return;
        f.Tileset = Ground(w, t);
        var tr = new AITileReader(w);
        tr.Read(t, out var c);
        f.Dug = c.HasDug; f.Wet = c.HasWatered;
        try { f.Crop = AIFarm.CropsInView(w, me).TryGetValue(t, out var crop) ? crop.id.ToString() : ""; } catch { f.Crop = null; }
        if (seed != ObjectID.None) { try { f.SeedGrounds = AIBasePlan.SeedGrounds(w, p, seed); } catch { f.SeedGrounds = null; } }
    }
}
