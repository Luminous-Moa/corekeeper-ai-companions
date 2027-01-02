// AIBrain — 채집 이어 캐기's wiring (2026-11-15, work/2026-11/2026-11-15-채집이어캐기/impl.md; the rules and numbers are
// Core/AIGatherMore.cs). The goal checks, planner, gather script and root group share these per-member decisions.
//  - armed: a measured gather step without max_count, a request ceiling or a hand-rule end, including host goals.
//  - on: an armed step whose progress reached its count. CheckDone then keeps the step (returns false) until a stop
//    condition holds (AIGatherMore.StopWhy), then completes it on the old path with its own words (why_ended).
//  - the script's look while on (GatherFacts.More): the rows of the step's item and of every extra item (More), each left
//    out (MoreOut) for no room, a base, another member still short of it, more than MaxHits hits or the pick's durability.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    // per member (AIAgent.Cur.Id), one step at a time (made again when the goal revision changes)
    private static readonly Dictionary<string, GatherMoreRun> _moreRuns = new Dictionary<string, GatherMoreRun>(StringComparer.Ordinal);
    private static GatherMoreRun MoreRun()
    {
        string id = AIAgent.Cur.Id ?? "";
        int rev = AIGoals.GoalRevision;
        if (!_moreRuns.TryGetValue(id, out var r) || r.Rev != rev) _moreRuns[id] = r = new GatherMoreRun { Rev = rev };
        return r;
    }
    private static GatherMoreRun MoreRunNow() => _moreRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.Rev == AIGoals.GoalRevision ? r : null;

    private static bool IsWallBlockItem(ObjectID id)
    {
        if (id == ObjectID.None) return false;
        try { return AIBaseWidenSteps.IsWallItem(id); } catch { return false; }
    }

    // why the step now is not armed (null: armed)
    internal static string GatherMoreOffWhy(World server = null)
    {
        var g = Goal;
        bool nonExplore = server != null
            ? IsNonExploreGatherGoal(server, g)
            : (g.IsReal && g.kind == GoalKind.Gather && _nonExploreGoalRev == AIGoals.GoalRevision && _nonExploreGoal);
        if (nonExplore) return "비탐험 대상(무덤)";
        int limits = 0; try { limits = AIExpedition.ActiveLimits().Count; } catch { }
        bool wallBlock = g.IsReal && g.kind == GoalKind.Gather && IsWallBlockItem(g.item);
        return AIGatherMore.OffWhy(g.IsReal && g.kind == GoalKind.Gather, AIGoals.MeasuredStep(g), g.maxCount, limits, g.endWhy, wallBlock);
    }
    // armed and not stopped: RootPull.Goal gives no count then (the root group never holds for the goal — the step does not end at it)
    internal static bool GatherMoreArmed => GatherMoreOffWhy() == null && MoreRunNow()?.StopCode == null;
    internal static bool GatherMoreOnActive => GatherMoreOffWhy() == null && MoreRunNow()?.On == true && MoreRunNow()?.StopCode == null;
    private static int GatherMorePickDur(World server, Entity player, bool wall = true)
    {
        try
        {
            GatherPickDurability(server, player, out int pickDur, out _, out _, out _, out _);
            if (pickDur >= 0) return pickDur;
            bool hasInfiniteTool = AIBody.PlannedMiningTool(server, player, wall, out _, out ObjectID toolId, out _, out _, out bool broken, out _)
                && toolId != ObjectID.None && !broken;
            return hasInfiniteTool ? -1 : 0;
        }
        catch { return -1; }
    }
    internal static bool GatherMoreHasWorkingPick(World server, Entity player, bool wall = true) => GatherMorePickDur(server, player, wall) != 0;
    private static bool GatherMoreOnNow(World server, Entity player, out long progress)
    {
        progress = 0;
        if (GatherMoreOffWhy(server) != null || MoreRunNow()?.StopCode != null) return false;
        // a step met with nothing gathered in it is not gone on (GatherMoreHold: met)
        return AIGoals.StepProgress(server, player, out _, out long acquired, out _, out progress) && progress >= Goal.count && (MoreRunNow()?.On == true || acquired > 0);
    }

    // the report's step.more (null: not a gather step — no field) and step.over
    internal static string GatherMoreWord(World server, Entity player)
    {
        var g = Goal;
        if (!g.IsReal || g.kind != GoalKind.Gather) return null;
        string off = GatherMoreOffWhy(server);
        return AIGatherMore.Word(off, off == null && GatherMoreOnNow(server, player, out _));
    }

    // the step's item, every extra item (filled or not) and the materials the build wants: what a gain is a rise of
    private static HashSet<ObjectID> GatherMoreItems(World server, Entity player, bool wanted)
    {
        var s = new HashSet<ObjectID>();
        if (Goal.item != ObjectID.None) s.Add(Goal.item);
        try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (Enum.TryParse(x.Item, out ObjectID id) && id != ObjectID.None && !IsWallBlockItem(id)) s.Add(id); } catch { }
        if (wanted) foreach (var w in S._wantedNow) if (w != ObjectID.None) s.Add(w);
        return s;
    }
    private static long GatherMoreGain(World server, Entity player)
    {
        long n = 0;
        try { var inv = AIBody.InventoryCounts(server, player); foreach (var id in GatherMoreItems(server, player, true)) if (inv.TryGetValue(id, out int c)) n += c; } catch { }
        return n;
    }

    // ---- AIGoals.CheckDone: true keeps the step (it goes on, or its stop waits for a retreat / eating); false completes it
    // as before — detail is then the stop's words when the keep-going ended it
    internal static bool GatherMoreHold(World server, Entity player, float now, ref string detail)
    {
        var g = Goal;
        if (!g.IsReal || g.kind != GoalKind.Gather) return false;
        if (IsNonExploreGatherGoal(server, g)) return false;
        if (!AIGoals.StepProgress(server, player, out _, out long acquired, out _, out long progress) || progress < g.count) return false;   // ended by max_s / the hand rules: as before
        if (GatherMoreOffWhy(server) != null) return false;
        var run = MoreRun();
        if (run.StopCode != null) return false;
        // a step met with nothing gathered in it (a total already in the bag at its start, or brought by others): completed as
        // before — the keep-going is for a step that was gathering (the next plan step waits for nothing)
        if (!run.On && acquired <= 0) { run.StopCode = AIGatherMore.Met; AIPlayerSpikeMod.Log(AIGatherMore.MetLine(g.item.ToString(), g.count, progress)); return false; }
        if (!run.On) { run.On = true; run.At = now; run.CountAt = g.count; run.DownsAt = AIVitals.Downs; run.LastGainAt = now; AIPlayerSpikeMod.Log(AIGatherMore.OnLine(g.item.ToString(), g.count, progress)); }
        run.Tick(GatherMoreGain(server, player), now);
        var f = GatherMoreFacts(server, player, now, run, progress);
        string code = AIGatherMore.StopWhy(f);
        if (code == null) return true;
        string cat = _gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var gr) && gr.St != null && gr.GoalRev == AIGoals.GoalRevision ? gr.St.CommitCat : "";
        bool running = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running;
        if (AIGatherMore.HoldEnd(false, cat, running)) return true;   // 끊지 않음: the retreat / eating ends first
        run.StopCode = code; run.Over = Math.Max(0L, progress - g.count);
        string what = g.countIs == AIGoalCount.Total ? "가방 합계" : "요청 수량 확보";
        detail = AIGatherMore.EndDetail(what, progress, g.count, code, f);
        AIPlayerSpikeMod.Log(AIGatherMore.StopLine(g.item.ToString(), g.count, progress, code, AIGatherMore.StopWords(code, f)));
        return false;
    }
    private static AIGatherMore.Facts GatherMoreFacts(World server, Entity player, float now, GatherMoreRun run, long progress)
    {
        var g = Goal;
        var f = new AIGatherMore.Facts { Upper = run.Upper, Fight = run.Fight, OneHit = run.OneHit, Retreated = run.Retreated, Done = run.Done ?? "",
            Over = Math.Max(0L, progress - g.count), OverCap = AIGatherMore.OverCapFor(g.count),
            SinceGain = run.LastGainAt >= 0f ? now - run.LastGainAt : 0f, MaxS = g.maxSeconds > 0 && now - g.startTime >= g.maxSeconds };
        try { f.UpperDown = AIPlanner.IsUpperDown; } catch { }
        try { f.Down = AIVitals.Downs > run.DownsAt; } catch { }
        try { f.BagEmpty = AIBody.BagEmptySlots(server, player); } catch { }
        try
        {
            bool any = false, room = false;
            foreach (var id in GatherMoreItems(server, player, false)) { int u = RootPull.RoomUnits(server, player, id, 0); if (u < 0) { room = true; break; } any = true; if (u > 0) room = true; }
            f.RoomNone = any && !room;
        }
        catch { }
        try { f.HealFood = CountHealingInInventory(server, player); } catch { }
        try { f.HungerFood = AIFood.CountInBag(server, player); } catch { }
        try
        {
            var em = server.EntityManager;
            if (em.HasComponent<HealthCD>(player)) { var h = em.GetComponentData<HealthCD>(player); f.Hp = h.health; f.MaxHp = AIExperience.MaxHp(em, player, h); }
            if (em.HasComponent<HungerCD>(player)) f.Hunger = em.GetComponentData<HungerCD>(player).hunger;
        }
        catch { }
        return f;
    }

    // Counts healing eatables across the full ContainedObjectsBuffer without intermediate collection allocations.
    private static int CountHealingInInventory(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int total = 0;
        for (int i = 0; i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info == null || info.objectType != ObjectType.Eatable) continue;
            if (string.IsNullOrEmpty(AIItems.HealInfo(server, id, buf[i].variation))) continue;
            total += info.isStackable ? buf[i].amount : 1;
        }
        return total;
    }

    // ---- AIGoals.RefreshCompletion: the observation while it goes on (no number in it: it changes only when the state does).
    // 검수 중1: only for a step that goes on (GatherMoreOnNow: on, or something gathered in it) — a step met with nothing
    // gathered (met) keeps the old words, which are then its why_ended
    internal static string GatherMoreObserved(World server, Entity player, string observed, string what)
    {
        var g = Goal;
        if (!g.IsReal || g.kind != GoalKind.Gather || !GatherMoreOnNow(server, player, out _)) return observed;
        return AIGatherMore.Observation(what, g.count);
    }

    // ---- AIGoals.RecordEnded: the ended row's over / more_stop when the step went on past its count
    internal static void GatherMoreEnded(List<AIGoalCount.EndedRow> ended, AIGoal g, string end)
    {
        var run = MoreRunNow();
        if (run == null || !run.On || g == null || g.kind != GoalKind.Gather || ended == null || ended.Count == 0) return;
        var row = ended[ended.Count - 1];
        if (row.Item != g.item.ToString()) return;
        // 검수 하: the real reason — the stop's code; else the step was no longer armed when it ended (hand_end: the hand rules
        // ended it, max_count: a request ceiling came); else step.stop (upper) or the end
        // itself (replaced · cancelled · blocked …)
        string off = GatherMoreOffWhy();
        row.MoreStop = run.StopCode ?? (off != null && off != "kind" ? off : end == "completed" ? AIGatherMore.Upper : end);
        long prog = g.countIs == AIGoalCount.Total ? row.HaveThen : row.Got;   // the step's progress when it ended (-1 not known)
        row.Over = run.StopCode != null ? run.Over : prog >= 0 ? Math.Max(0L, prog - g.count) : -1;
    }

    // ---- AIPlanner.ApplyStep: step.count changed — at or under the progress the step ends at the next check (brief 79: 'bis
    // 진행 이하로 주면 바로 끝난다'), over it the step is an ordinary one again until it reaches the new count
    internal static void GatherMoreCount(World server, Entity player, int count)
    {
        if (Goal.kind != GoalKind.Gather || GatherMoreOffWhy(server) != null) return;
        if (!AIGoals.StepProgress(server, player, out _, out _, out _, out long progress)) return;
        var run = MoreRun();
        if (count <= progress) { run.Upper = true; AIGoals.CheckSoon(); }
        else if (run.On && run.StopCode == null) { run.On = false; run.Done = ""; AIPlayerSpikeMod.Log(AIGatherMore.ReadyLine(Goal.item.ToString(), count, progress)); }
    }

    // ---- AIPlanner.OnFightEnded: a fight that calls fight_end (AIFightLog.ShouldReport) while it goes on stops it
    internal static void GatherMoreFight(FightRecord f)
    {
        var run = MoreRunNow();
        if (run != null && run.On && run.StopCode == null && AIFightLog.ShouldReport(f)) { run.Fight = true; AIGoals.CheckSoon(); }
    }

    // ---- the gather script's pick (AIBrain.GatherScript.cs, before Decide): this member's mark for the others (4.3), and while
    // it goes on the rows' More / MoreOut and the extra items in the counted set
    private static void GatherMoreFill(World server, Entity player, Preparation prepared, AIObservation o, List<AICandidate> cands, List<GatherRow> rows, GatherFacts f)
    {
        float now = f.Now;
        bool on = GatherMoreOnNow(server, player, out long progress);
        if (!on) { try { if (AIGoals.StepProgress(server, player, out _, out _, out _, out long p)) progress = p; } catch { } }
        AIGatherMore.SetMark(AIAgent.Cur.Id, Goal.item.ToString(), progress < Goal.count, o.pos.x, o.pos.z, now);
        if (!on) return;
        f.More = true;
        var extras = new HashSet<ObjectID>();
        try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (Enum.TryParse(x.Item, out ObjectID id) && id != ObjectID.None && !IsWallBlockItem(id)) extras.Add(id); } catch { }
        // the extra items are counted for the gains too (the script's progress clock), item by item
        if (f.GoalItems != null && extras.Count > 0)
        {
            var items = new List<int>(f.GoalItems); foreach (var id in extras) if (!items.Contains((int)id)) items.Add((int)id);
            f.GoalItems = items.ToArray();
        }
        var tiles = new AITileReader(server);
        int est = 0, rootDmg = 0, breakDmg = 0, pickDur = GatherMorePickDur(server, player, wall: true), rootPickDur = GatherMorePickDur(server, player, wall: false), hoeDur = AIHoeFloor.BestHoeDurability(server, player);
        try { est = AITunnel.PlannedDamage(server, player, out _, out _); rootDmg = AITunnel.PlannedDamage(server, player, out _, out _, wall: false); breakDmg = AITunnel.PlannedBreakDamage(server, player, rootDmg, out _); } catch (Exception e) { AIPlayerSpikeMod.LogError("gather more: damage read failed", e); }
        var room = new Dictionary<ObjectID, bool>();
        bool Room(ObjectID id) { if (!room.TryGetValue(id, out bool r)) { int u = -1; try { u = RootPull.RoomUnits(server, player, id, 0); } catch { } room[id] = r = u != 0; } return r; }
        string me = AIAgent.Cur.Id ?? "";
        for (int i = 0; i < cands.Count && i < rows.Count; i++)
        {
            var c = cands[i]; var t = c.kind == "expedition_resume" && c.resume != null ? c.resume : c; var r = rows[i];
            if (c.kind == "expedition_resume") { r.More = r.Progress; continue; }
            var items = GatherMoreProducts(server, t);
            bool extra = false; foreach (var id in items) if (extras.Contains(id)) extra = true;
            r.More = r.Progress || extra;
            if (!r.More) continue;
            var gatherTargets = t.kind == "gather_group" && t.gather != null ? t.gather.Targets : null;
            bool isHoe = t.kind == "hoe_tile" || (gatherTargets != null && gatherTargets.Length > 0 && gatherTargets[0].Kind == "hoe_tile");
            int hits = -1; bool pick = isHoe || t.kind == "mine" || t.kind == "dig" || t.kind == "root" || t.kind == "gather_group";
            try { hits = isHoe ? 1 : GatherMoreHits(server, player, prepared, tiles, t, r, est, rootDmg, breakDmg); } catch { hits = -1; }
            bool noRoom = items.Count > 0; foreach (var id in items) if (Room(id)) noRoom = false;
            bool inBase = false;
            try { inBase = !isHoe && t.kind != "pickup" && (AIEdge.IsProtectedRoot(t.tile) || AIEdge.IsProtectedGatherWall(t.tile)); } catch { }
            var names = new List<string>(); foreach (var id in items) names.Add(id.ToString());
            bool yields = AIGatherMore.Yields(me, names, t.tile.x, t.tile.y, now);
            int usePickDur = isHoe ? hoeDur : t.kind == "root" ? rootPickDur : pickDur;
            r.MoreOut = AIGatherMore.TargetOut(hits, usePickDur, pick, inBase, yields, noRoom) ?? "";
            if (r.MoreOut == "" && hits == 0 && (t.kind == "mine" || t.kind == "root" || t.kind == "break")) r.MoreOut = "tool";   // its tool does no damage to it (an extra item's wall the build did not judge)
        }
    }
    // what a choice gives: the learned drops, a group's resources, its item, the wall's / ore's item, a dig's label
    private static List<ObjectID> GatherMoreProducts(World server, AICandidate t)
    {
        var l = new List<ObjectID>();
        if (t.gives != null) foreach (var x in t.gives) if (x != ObjectID.None && !l.Contains(x)) l.Add(x);
        if (t.resources != null) foreach (var res in t.resources) { string it = res.Split('@')[0]; if (AIGoals.TryItemPublic(it, out ObjectID rid, out _) && !l.Contains(rid)) l.Add(rid); }
        if (l.Count == 0 && t.itemId != ObjectID.None) l.Add(t.itemId);
        if (l.Count == 0 && t.kind != "dig") { try { var p = AIGathering.ProductOf(server, t); if (p != ObjectID.None) l.Add(p); } catch { } }
        const string seenLabel = "보이는 채집 대상 ";
        if (l.Count == 0 && (t.targetLabel ?? "").StartsWith(seenLabel, StringComparison.Ordinal) && AIGoals.TryItemPublic(t.targetLabel.Substring(seenLabel.Length).Trim(), out ObjectID lid, out _)) l.Add(lid);
        return l;
    }
    // the hits a target takes with the tool it is broken with (-1 not read): a wall with the planned mining damage, a big root
    // with the root damage (the pick: RootSkill), an object with the object damage (BreakSkill swings the weapon), a dig its
    // planned way's hits (plan.totalHits), a group its hardest member
    private static int GatherMoreHits(World server, Entity player, Preparation prepared, AITileReader tiles, AICandidate t, GatherRow r, int est, int rootDmg, int breakDmg)
    {
        switch (t.kind)
        {
            case "mine": return WallHits(server, tiles, t.tile, est);
            case "root": return RootHits(server, tiles, t.tile, rootDmg);
            case "dig":
            {
                long k = ((long)t.tile.x << 32) ^ (uint)t.tile.y;
                int h = r.Hits;
                if (prepared.Context.Plans.TryGetValue(k, out var planned) && planned.plan != null) h = planned.plan.totalHits;
                if (t.digAvoidExplosive && prepared.Context.Plans.TryGetValue(NoExplosiveKey(k), out var round) && round.plan != null) h = round.plan.totalHits;
                return h;
            }
            case "break":
            {
                var em = server.EntityManager;
                if (t.entity == Entity.Null || !em.Exists(t.entity) || !em.HasComponent<HealthCD>(t.entity)) return -1;
                int hp = em.GetComponentData<HealthCD>(t.entity).health, red = em.HasComponent<DamageReductionCD>(t.entity) ? em.GetComponentData<DamageReductionCD>(t.entity).reduction : 0;
                return AIPathBreak.Hits(true, hp, red, breakDmg);
            }
            case "gather_group":
            {
                int most = -1;
                if (t.resources != null)
                    foreach (var res in t.resources)
                    {
                        int at = res.IndexOf('@'); if (at < 0) continue;
                        var xy = res.Substring(at + 1).Split(',');
                        if (xy.Length != 2 || !int.TryParse(xy[0], out int x) || !int.TryParse(xy[1], out int y)) continue;
                        var p = new int2(x, y);
                        int h = WallHits(server, tiles, p, est); if (h < 0) h = RootHits(server, tiles, p, rootDmg);
                        if (h > most) most = h;
                    }
                return most;
            }
        }
        return -1;
    }
    private static int WallHits(World server, AITileReader tiles, int2 p, int dmg)
    {
        if (!tiles.HasWall(p, out TileCD w, out _, out _)) return -1;
        bool known = AIWallData.TryGet(server, w.tileset, out int hp, out int red, out _);
        return known ? AIPathBreak.Hits(true, hp, red, dmg) : -1;
    }
    private static int RootHits(World server, AITileReader tiles, int2 p, int dmg)
    {
        foreach (var layer in tiles.Layers(p))
        {
            if (layer.tileType != TileType.bigRoot) continue;
            bool known = AIWallData.TryGetTile(server, TileType.bigRoot, layer.tileset, out int hp, out int red, out _);
            return known ? AIPathBreak.Hits(true, hp, red, dmg) : -1;
        }
        return -1;
    }

    // ---- after the script's pick: a retreat (R1), a one-hit enemy near and the script's own verdict stop the keep-going
    private static void GatherMoreAfter(GatherScriptState st, GatherPick d, GatherFacts f)
    {
        if (!f.More) return;
        var run = MoreRun();
        bool soon = false;
        if (StepScriptState.IsRetreatRule(d.Rule) && !run.Retreated) { run.Retreated = true; soon = true; }
        if (f.OneHitNear && !run.OneHit) { run.OneHit = true; soon = true; }
        if (st.MoreDone != "" && run.Done != st.MoreDone) { run.Done = st.MoreDone; soon = true; AIPlayerSpikeMod.Log($"SCRIPT more done: {st.MoreDone}{(st.MoreOutText == "" ? "" : " (left out: " + st.MoreOutText + ")")}"); }
        if (soon) AIGoals.CheckSoon();
    }
}
