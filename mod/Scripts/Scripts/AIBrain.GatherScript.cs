// AIBrain — the gather script's wiring (채집 스크립트 2026-11-11; the rules and their numbers are Core/AIGatherScript.cs).
// The gather script chooses from observed rows. The next tick checks the target and motion boundary.
// What the script changes of the build while it is in charge (gather goal):
//  - the goal's targets all stay direct choices (AIExpedition.Compose keepGoalDirect) — the script does not walk the list;
//  - with no goal step in view, the map verdict's dig choices are built (CandBuild.ExploreSteps → JudgeDigs);
//  - the walking exits get their verdict here (AITravel.Judge: the same look), not on their text.
// Player.log records each pick, replan and per-goal progress summary.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    public const float GatherScriptHeartbeatSeconds = 5f;   // a running action is looked at again at least this often
    public const float GatherTidyWaitSeconds = 10f;   // the request upward waits this long at most, with nothing at work, for the full bag's sort to start
    private sealed class GatherScriptRun : WalkingPickRun<GatherScriptState>
    {
        public GatherScriptRun() : base(GatherPickWords) { }
        public int GoalRev = -1;
        public AICandidate Pick; public GatherPick Decision; public GatherRow Row; public bool Pending;
        public string Blocked = "";   // the pick's "갈 수 없는 대상" for its request upward (the build's block note, GatherScriptPick)
        public float Standing, LastFrame = -1f, LastStats = -1f; public int UpperCalls;
        public float TidyWaitAt = -1f;   // since when the request upward waits for the full bag's sort (-1: it does not)
        public readonly DetonateLimits Det = new DetonateLimits();   // 폭발 벽 2차 반영 2: the R6x limits per cluster, kept over goals
    }
    // per character (member id); not part of the recorded brain state (like the no-progress watch)
    private static readonly Dictionary<string, GatherScriptRun> _gsRuns = new Dictionary<string, GatherScriptRun>(StringComparer.Ordinal);
    private static GatherScriptRun GsRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_gsRuns.TryGetValue(id, out var r)) _gsRuns[id] = r = new GatherScriptRun();
            return r;
        }
    }
    // The build reads the goal kind even when another activity has control.
    internal static bool GatherScriptGoal => Goal.kind == GoalKind.Gather;
    internal static bool GatherScriptInCharge => GatherScriptGoal && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    // the script's self-recovery reached "dig": the map verdict's way out to known ground is wanted too
    internal static bool GatherScriptWayOut => GatherScriptGoal && _gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && r.St.PreferDig;
    // 채집 손 규칙 (dev-04 분석 6, pingpong-h1.md 5절 후보 2): Q1 put the remembered targets off (no trip held) —
    // they are not where the script goes now, so the build makes the exploration's dig choices as with no remembered target
    internal static bool GatherHandPutOff => GatherScriptGoal && _gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && r.GoalRev == AIGoals.GoalRevision && r.St.HandPutOff;   // the state of this step, not one left from an earlier goal

    internal static bool GatherRememberedAllResting(List<AICandidate> remembered, float2 mePos, float now)
    {
        if (!GatherScriptGoal || remembered == null || remembered.Count == 0) return false;
        if (!_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) || r.St == null || r.GoalRev != AIGoals.GoalRevision) return false;
        bool anyProgress = false;
        foreach (var c in remembered)
        {
            if (!c.progress) continue;
            anyProgress = true;
            float dist = math.distance(mePos, (float2)c.tile);
            if (!r.St.IsRememberedResting(c.key, c.tile.x, c.tile.y, dist, now)) return false;
        }
        return anyProgress;
    }

    internal static (int x, int y)? GatherExploreToward(List<AICandidate> remembered, float2 mePos, float now)
    {
        if (!GatherScriptGoal) return null;
        GatherScriptState st = null;
        if (_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && r.GoalRev == AIGoals.GoalRevision)
        {
            st = r.St;
            int obsNow = -1;
            try { obsNow = AITravel.ObservedCount; } catch { }
            var hint = st.FogHint(now, mePos.x, mePos.y, obsNow);
            if (hint.HasValue) return hint;
        }
        if (remembered == null || remembered.Count == 0) return null;
        float bestD = float.MaxValue;
        (int x, int y)? best = null;
        foreach (var c in remembered)
        {
            if (!c.progress || c.digExplosive) continue;
            if (st != null && st.IsHardDeferred(c.key, now)) continue;
            float d = math.distance(mePos, (float2)c.tile);
            if (d < bestD) { bestD = d; best = (c.tile.x, c.tile.y); }
        }
        return best;
    }

    private static GatherScriptState GsState(GatherScriptRun run, float now)
    {
        int rev = AIGoals.GoalRevision;
        if (run.St != null && run.GoalRev == rev) return run.St;
        if (run.St != null) GatherScriptStats(run, now, "goal changed");
        uint seed = run.St != null ? run.St.Seed * 1664525u + 1013904223u : (uint)Environment.TickCount ^ (uint)(AIAgent.Cur.Id ?? "").GetHashCode();
        run.St = new GatherScriptState(seed); run.St.ShareLimits(run.Det); run.St.Way = AIWayLayer.Memory.Of(); run.GoalRev = rev; run.Standing = 0f; run.UpperCalls = 0; run.LastStats = now; run.Pending = false; run.Pick = null; run.IdleSince = -1f;   // 실기 1: the first pick of a goal has no "stood" (the time before the goal is not the script's)
        AIPlayerSpikeMod.Log($"SCRIPT gather script in charge of goal '{Goal.Text}' (rev {rev}); seed={run.St.Seed} (the weighted picks replay from this seed and the draw numbers on the pick lines)");
        return run.St;
    }
    private static void GatherScriptStats(GatherScriptRun run, float now, string why)
    {
        if (run.St == null || run.St.Decisions == 0) return;
        run.LastStats = now;
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.StatsText(run.Standing, run.UpperCalls)}; excluded now {run.St.ExcludedCount(now)}");
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.HandStatsText()}");   // 채집 손 규칙: the answers by line, the off-ore walls
    }

    // Every frame of the brain tick: the seconds the body stood with nothing running while the script was in charge.
    internal static void GatherScriptWake(string why)
    {
        if (!GatherScriptInCharge) return;
        _needCall = true; _needReason = why; _retryAt = 0f; _lastCallStart = -999f;
    }

    private static void GatherScriptFrame(World server, Entity player, float now, bool running)
    {
        var run = GsRun;
        float dt = run.LastFrame < 0f ? 0f : math.min(0.5f, now - run.LastFrame);
        run.LastFrame = now;
        if (!GatherScriptInCharge)
        {
            // 실기 1: time outside the script (a fight or another step) is not its wasted time; where the fight was is kept
            if (run.St != null) run.St.Away();
            if (GatherScriptGoal && (AICombatChoices.On || S._inCombat)) { try { var fp = AIBody.Pos(server, player); AIWayLayer.Memory.NoteFight(AIAgent.Cur.Id, now, fp.x, fp.z); } catch { } }
            return;
        }
        if (run.St == null) return;
        if (!running) run.Standing += dt;
        if (run.GoalRev == AIGoals.GoalRevision && now - run.LastStats >= 60f) GatherScriptStats(run, now, "60s");
    }
    // 채집 전투 사건 등록 (gatherreg 2026-11-14, 전투 impl-2a2 6절): the frame above does not run while the combat script holds the
    // fight — its Taken / Released tell this script instead (Core/AIGatherScript.cs GatherCombatHold): Away at Taken and at
    // Released, and Released's At / X / Y (the last held frame) as the fight's place, kept only when later than the frame's own
    // note. Registered before the first brain tick. The handlers record a fight's place only at a gather step, as the frame does.
    private static readonly GatherCombatHold _gsCombat = GatherCombatHold.Listening(GatherScriptCombatAway, GatherScriptCombatPlace);
    private static void GatherScriptCombatAway(string member) { if (_gsRuns.TryGetValue(member ?? "", out var g) && g.St != null) g.St.Away(); }
    private static void GatherScriptCombatPlace(string member, float at, float x, float y) { if (GatherScriptGoal && _gsRuns.ContainsKey(member ?? "")) AIWayLayer.Memory.NoteFight(member, at, x, y); }

    // From OnSkillEnded: the script learns how what it started ended.
    private static void GatherScriptEnded(AISkill s, float now)
    {
        if (!GatherScriptGoal || string.IsNullOrEmpty(s.Key)) return;
        if (!_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return;
        if (!_applying) run.IdleSince = now;   // nothing runs from here until the next pick starts
        int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
        if (AIDetonateRules.HeldByBlast(endStatus, s.Key, AIDetonate.BlastBlockAt, now)) { endStatus = 2; AIPlayerSpikeMod.Log($"SCRIPT end of {s.Key} counted as cancelled (the blast move filter held it: {s.Reason})"); }   // 폭발 벽 2차 검수 반영 4
        if (s is EatSkill gEs)
        {
            if (!gEs.Consumed) run.St.RollbackUnappliedEat(s.Key);
            else run.St.ClearEatCommit();
            if (gEs.FailedByCooldown) { run.St.ClearCommit(); return; }
        }
        int obsNow = -1;
        try { obsNow = AITravel.ObservedCount; } catch { }
        try { run.St.NoteEnd(s.Key, endStatus, s.Reason, now, GatherScriptParams.For(AIAgent.Cur.Id), s.FailHead, s.End, s.EndValue?.WayId ?? -1, s.FailedUnseen, obsNow); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: end note failed", e); }
        if (run.St.DetonateOutNote != null) { AIPlayerSpikeMod.Log(run.St.DetonateOutNote); run.St.DetonateOutNote = null; }   // 폭발 벽 2차 C5
    }

    private static void ClearGatherPick(GatherScriptRun run)
    {
        if (run.Pending && run.Decision != null && run.Decision.Replan && run.GoalRev == AIGoals.GoalRevision)
            run.St?.CancelPendingReplan(run.Decision);
        ClearUnappliedCommit(run.St, run.Pick, run.Pending);
        run.Pending = false; run.Pick = null; run.Row = null; run.Decision = null;
    }

    private static bool GatherScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        try { GatherScriptPick(server, player, now, prepared, o, cands); return true; }
        catch
        {
            if (_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) ClearGatherPick(run);
            DropHeld("gather pick failed");
            CheckGoalAfterGatherPickFailure(server, player, now, prepared, cands);
            throw;
        }
    }
    private static void GatherScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = GsRun; var st = GsState(run, now); var P = GatherScriptParams.For(AIAgent.Cur.Id);
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        var rows = new List<GatherRow>(cands.Count);
        AIExploreJudge.Look look = null; AITravelRules.Cell at = AITravel.Cell(AIBody.TileOf(o.pos)); AIAreaRules.Map areas = null; int headWalk = -2;
        // the place of a fight just now (15 s: the "방금까지 싸운 적" window); it keeps no target inside the main base out (an exit goes on)
        float2 fight = default; bool fightPlace = AIWayLayer.Memory.Of()?.FightPlace(now, 15f, AICombatChoices.AllKilledAt, out fight.x, out fight.y) ?? false;
        foreach (var c in cands)
        {
            var t = c.kind == "expedition_resume" && c.resume != null ? c.resume : c;
            var r = new GatherRow
            {
                Kind = c.kind ?? "", Key = t.key ?? "", Progress = c.progress, ComesByItself = t.comesByItself, DigOut = t.digOut, DigMark = t.exploreDig, ExitMark = t.exploreExit, Blind = t.digBlind,
                EstSeconds = t.exploreEstSeconds, HasFill = t.exploreHasFill,
                Remembered = (t.targetLabel ?? "").StartsWith(AIFieldChoices.RememberedOreLabel, StringComparison.Ordinal),
                Heal = c.kind == "eat" && (c.combatHeal || c.healOverTime),
                Dist = math.distance(o.pos.xz, (float2)t.tile), Group = t.resources != null && t.resources.Length > 0 ? t.resources.Length : 1,
                ExKey = GatherScriptState.ExKeyOf(t.kind ?? "", t.key ?? "", t.itemId.ToString(), t.tile.x, t.tile.y),
            };
            // 채집 동선 2026-11-11: where the target is, and for a dig the way this build planned to it (tiles of the route,
            // cells to break) — the script takes the target whose way costs least. Only this build's own plans are read.
            if (t.kind == "dig" || t.kind == "mine" || t.kind == "break" || t.kind == "root" || t.kind == "pickup" || t.kind == "gather_group" || t.kind == "hoe_tile") { r.X = t.tile.x; r.Y = t.tile.y; r.HasPos = true; }
            if (t.kind == "dig")
            {
                if (t.digBlind)
                {
                    if (TryBlindCachedPlan(prepared.Context.Plans, t.tile, prepared.Context.Trapped, out var blindPlan, t.digMaxFills)) { r.Walk = blindPlan.path.Count; r.Walls = blindPlan.walls.Count; r.Route = blindPlan.path; }
                }
                else
                {
                    if (prepared.Context.Plans.TryGetValue(((long)t.tile.x << 32) ^ (uint)t.tile.y, out var planned) && planned.plan != null) { r.Walk = planned.plan.path.Count; r.Walls = planned.plan.walls.Count; r.Route = planned.plan.path; }
                    if (t.kind == "dig" && t.digAvoidExplosive && prepared.Context.Plans.TryGetValue(NoExplosiveKey(((long)t.tile.x << 32) ^ (uint)t.tile.y), out var round) && round.plan != null) { r.Walk = round.plan.path.Count; r.Walls = round.plan.walls.Count; r.Route = round.plan.path; }
                }
            }
            if (c.kind == "continue") r.Route = RunningPlannedRoute(server, player, o, cur);
            // a walking exit: what a walk through its gate reaches without coming back through the space it was offered for
            // (the observed map only, AITravel.Judge — the look the exploration goal's verdicts use; a corridor way: without
            // coming back over the cell the character stands on).
            // 채집 출구 판정 2026-11-12 (gatherdir-review-1 고치면 좋을 것 1; Grok t=537~541, 실기 8판 B3): only the body's cell
            // was forbidden, so every gate of a space reached the same far new ground back through the space, and the
            // direction / remembered-target / given-up scores could not tell the exits apart. The space is forbidden now,
            // with the same cache key as AITravel.ExitVerdict (the area's index + 1).
            if (c.kind == "explore" || c.kind == "travel_turn")
            {
                try
                {
                    if (look == null) look = AITravel.Judge(at);
                    var gate = AITravel.Cell(c.tile); var here = at;
                    AIAreaRules.Area space = null;
                    if (c.exploreArea != 0) { if (areas == null) areas = AITravel.Areas(at); space = AITravel.AreaById(areas, c.exploreArea); }
                    var v = space != null ? look.Exit(gate, cell => space.Contains(cell), space.Index + 1) : look.Exit(gate, cell => cell.Equals(here));
                    r.ReadExit(look, v, gate, here, space, st, ref headWalk);
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: exit verdict failed", e); r.ExitMark = AIExploreJudge.ExitKnown; }
            }
            if ((c.kind == "explore" || c.kind == "travel_turn") && c.exploreEntrance) r.Entrance = true;   // the way in (AITravel.FillExitValues)
            if (c.kind == "explore" || c.kind == "travel_turn") { r.DeadEnd = c.exploreDeadEndShape; r.Mouth = MoveMouth(c.exploreMouth); }   // the map's dead-end shape (a dead end's record is the failure memory's), the mouth cells the memory is asked with
            if (c.kind == "explore" || c.kind == "travel_turn") r.Visits = c.exploreVisits;   // 갈래 유지: the times gone through, from the exit's own record
            // 실기 2 ('기억한 상자로 가기' picked as a target, 26 tiles back, nothing gained, again 13 s later): a walk counts as a
            // gather target only when it goes to something that is gathered — a remembered ore, a visible goal target, a dropped
            // item, an object that yields; a walk to a chest or a station is a separate step
            if (t.kind == "dig" && r.Progress && t.exploreDig == 0 && !r.Remembered && (t.gives == null || t.gives.Count == 0)
                && !(t.targetLabel ?? "").StartsWith("보이는 채집 대상 ", StringComparison.Ordinal) && !(t.targetLabel ?? "").StartsWith("아이템 ", StringComparison.Ordinal)) r.Progress = false;
            // 실기 3 고칠 것 4 (C2 t=2563.3: the combat mode ended on "모두 처치", yet the copper 3-8 tiles away was left out as the
            // fight place): a fight whose foes were all seen dead leaves no place to keep away from (the mode's all-killed end
            // is at most 1 s before the last fight frame)
            // 사용자 플레이 2 (쓰러짐 2·3: R6a picked a dig whose way broke a WallNaturalExplosiveBlock): the build's hazard fact on
            // a dig (its planned way, AIWallRisk.RouteText), a mine (its own wall) or a gather group (its members' walls, 검수 1 S2) — never the script's
            if (t.kind == "dig" && t.exploreDig == 0 && t.digExplosive || (t.kind == "mine" || t.kind == "gather_group") && t.explosiveWall) r.Explosive = true;
            // 폭발 벽 2차 C5 (detonate2-design 3절): an Explosive dig only (not a mine or a group, S9) may be lit open — the cheap
            // preconditions here, the judge at the skill's start (S10)
            if (r.Explosive && t.kind == "dig" && t.exploreDig == 0 && AITestSwitches.DetonateAuto)
            {
                try
                {
                    var dp = PlanC(server, player, t.tile, out _);
                    if (AIDetonate.ScriptRow(server, player, dp, o, out int2 de, out string dck, out string dwhy)) { r.Detonate = true; r.DetonateCost = GatherScriptState.DetonateCostTiles; r.DetonateKey = $"detonate:{de.x},{de.y}"; r.ClusterKey = dck; }
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: detonate row failed", e); }
            }
            if (fightPlace && (t.kind == "explore" || t.kind == "travel_turn" || !AIWayLayer.Memory.Home(t.tile.x, t.tile.y))) r.FightDist = math.distance(fight, (float2)t.tile);
            // 검수 1-3: how near the choice's place is to an enemy in view (the danger state leaves such places out)
            if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away")
                AIApproachRules.RowEnemies(t.hasTile, t.tile, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
            if (r.EnemyDist >= 0f) r.InBase = AIWayLayer.Memory.Home(t.tile.x, t.tile.y);
            rows.Add(r);
        }
        var f = new GatherFacts { Now = now, X = o.pos.x, Y = o.pos.z, Hp = o.health, MaxHp = o.maxHealth, Hunger = o.hunger, ReplanPending = AIPlanner.ReplanPending, HeadWalk = Math.Max(-1, headWalk), FightSpotParams = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id) };
        f.RunningKey = cur?.Key ?? "";
        f.ToolShort = Goal.kind == GoalKind.Gather && _toolShortRed > 0;   // the build found main goal targets or ways the tool cannot break
        f.HoeShort = Goal.kind == GoalKind.Gather && S._hoeShort;
        f.NoExplore = Goal.kind == GoalKind.Gather && _nonExploreGoal;
        f.NoExploreVisible = f.NoExplore && _nonExploreVisible;
        StepFoodFill(server, player, o, cands, rows, f);   // 체력 먹기 · 배고픔 먹기 순서: R3's heal numbers, R4's order facts
        AIApproachRules.FillStepEnemies(o, f, P);   // EnemyDist / OneHitNear as before, EnemyDistWay (R1 while careful), EnemyDistAware (R3)
        // 검수 1-5: progress is what the build wants gathered — the step's item and its missing materials (S._wantedNow); the
        // bag taking no more of the goal item is its own fact
        try
        {
            var inv = AIBody.InventoryCounts(server, player); var counted = new HashSet<ObjectID>();
            if (Goal.item != ObjectID.None && counted.Add(Goal.item) && inv.TryGetValue(Goal.item, out int have)) f.GoalCount += have;
            foreach (var w in S._wantedNow) if (w != ObjectID.None && counted.Add(w) && inv.TryGetValue(w, out int hw)) f.GoalCount += hw;
            // have-fix (have-drop.md): GoalCount falls when a material stops being short and leaves the set — 'gained' reads
            // the items one by one (GoalHave): the whole bag and the items counted now
            var goalBag = new Dictionary<int, int>(inv.Count); foreach (var kv in inv) goalBag[(int)kv.Key] = kv.Value;
            var goalItems = new int[counted.Count]; int gi = 0; foreach (var id in counted) goalItems[gi++] = (int)id;
            f.GoalBag = goalBag; f.GoalItems = goalItems;
        }
        catch { }
        try { f.BagFull = Goal.item != ObjectID.None && !AIBody.BagHasRoomFor(server, player, Goal.item); } catch { }
        try { if (!f.BagFull && RootPull.GoalBagFull(server, player, Goal.item)) f.BagFull = true; } catch { }   // rootfast 뿌리 남은 결함 하3: the goal item's stacks full at 9999 is a full bag too
        try { f.SeenCells = AITravel.ProgressBucketCount; f.ObservedCells = AITravel.ObservedCount; } catch { }
        if (cur is AIGatherSkill rootGroup && rootGroup.RootNow(out int2 rootAt)) { f.RunAt = true; f.RunX = rootAt.x; f.RunY = rootAt.y; }   // rootfast 뿌리 남은 결함 ③: a root group's place is its root now
        f.StallObjects = true; if (cur is AIGatherSkill nowGroup) f.RunObject = nowGroup.NowKey;   // 버섯 부수기 무진척: a no-progress step leaves out the object (the member the group works on now) with the choice
        var np = NoProgressNow; f.WatchStalled = np.Stalled; f.WatchTravelLike = np.TravelLike;
        // the member's failure memory and what it knows now (its map, the body, the window); the space of a cell
        int room = 0; try { areas = areas ?? AITravel.Areas(at); room = AITravel.AreaId(areas?.AreaAt(at)); } catch { }
        f.Way = AIWayLayer.Memory.Of(); f.WayNow = AIWayLayer.Memory.NowFor((at.X, at.Y), room, now);
        var roomAreas = areas;
        f.RoomAt = (x, y) => { try { return roomAreas != null ? AITravel.AreaId(roomAreas.AreaAt(new AITravelRules.Cell(x, y))) : 0; } catch { return 0; } };
        GatherHandFill(server, player, prepared, o, cands, rows, f);   // 채집 손 규칙 (AIBrain.GatherHand.cs): the facts the hand rules read

        GatherMoreFill(server, player, prepared, o, cands, rows, f);   // gathermore (AIBrain.GatherMore.cs): this member's mark; past the count the rows' More / MoreOut
        try { f.LeftTargets = AIExpedition.LeftOutGoalCells(prepared.Context.Query); } catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: the left-out goal targets failed", e); }   // said in '잠시 뺀 것'
        if (!f.BagFull || f.More || !AutoBagTidyPending(server, player)) run.TidyWaitAt = -1f;
        else
        {
            // a walk or a dig still at work ends first, then the sort starts: that time is not counted
            if (cur != null && !TravelStands()) run.TidyWaitAt = -1f;
            else if (run.TidyWaitAt < 0f) run.TidyWaitAt = now;
            if (run.TidyWaitAt < 0f || now - run.TidyWaitAt < GatherTidyWaitSeconds) f.ReplanPending = true;
        }
        var unlockRow = new GatherRow();
        if (AIWarpRuntime.TryUnlockRow(server, player, o, st, now, unlockRow)) rows.Add(unlockRow);
        else if (!rows.Exists(r => r.Progress && !r.Remembered && r.HasPos && r.DigMark == 0 && r.ExitMark == 0))
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var ore = rows[i];
                if (!ore.Progress || !ore.Remembered || ore.InHotZone || st.Excluded(ore.ExKey, now)) continue;
                var warpRow = new GatherRow();
                if (!AIWarpRuntime.TryBuildWarpRow(server, player, cands[i].tile, st, now, warpRow, false, null)) continue;
                rows.Add(warpRow);
                break;
            }
        }
        var d = st.Decide(rows, f, P);
        GatherMoreAfter(st, d, f);   // gathermore: a retreat, a one-hit enemy near or the script's verdict stops the keep-going
        // the request upward's "갈 수 없는 대상": the left-out goal ways' line keeps only the targets '잠시 뺀 것' does not count
        run.Blocked = _blockNote;
        if (d.Replan && d.TargetsSaid.Count > 0) try { run.Blocked = AIExpedition.BlockNoteWithout(_blockNote, prepared.Context.Query, d.TargetsSaid); } catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: the block note without the said targets failed", e); }

        float prepMs = RecordScriptDecision(now, prepared, o, cands);

        run.Pick = d.Index >= 0 && d.Index < cands.Count ? cands[d.Index] : null; run.Row = d.Index >= 0 ? rows[d.Index] : null; run.Decision = d; run.Pending = true; run.Id = _reqId; run.Rev = Revision;
        string stood = cur == null && run.IdleSince >= 0f ? $" stood={now - run.IdleSince:F2}s" : "";
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' trigger='{Trim(prepared.Trigger, 80)}' choices={cands.Count}"
            + $" similar={d.Similar} seed={d.Seed} draw={d.Draw} steps={st.StallSteps} fails={st.FailsInRow} excluded={st.ExcludedCount(now)} mem={d.MemSkips.Count} hp={o.health}/{o.maxHealth} hunger={o.hunger} have={f.GoalCount}{stood} running={(cur != null ? cur.Key : "-")} prep={prepMs:F1}ms");
        string ownRetry = st.TakeOwnRetryLog();
        if (ownRetry != null) AIPlayerSpikeMod.Log(ownRetry);
        GatherHandLog(st);
    }

    private static void GatherScriptApply(World server, Entity player, float now)
    {
        if (!_gsRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick; var d = run.Decision; var row = run.Row; run.Pick = null;
        if (d != null) { d.HasPendingReplan = false; d.HandAskChanged = false; }
        // 폭발 벽 2차 C5: R6x lights the way's explosive wall (DetonateSkill, its key = the commit's run key)
        if (d.Detonate && c != null && row != null) { AIPlayerSpikeMod.Log(d.DetonateNote); c = AIDetonate.ScriptCandidate(c, row.DetonateKey, row.ClusterKey); }
        if (run.Rev != Revision || !GatherScriptGoal) { ClearUnappliedCommit(run.St, c); AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (the goal changed before it was applied)"); _needCall = true; _needReason = "스크립트 선택 버림(목표가 바뀜)"; return; }
        if (!GatherScriptInCharge || StepScriptBlockedByCombat)
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply)");
            if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "채집 스크립트 선택 버림(상태가 바뀜)"; }
            return;
        }
        if (!d.Replan && (d.Tier == "warp" || c != null && c.kind != "wait")) AIGoals.ClearBoatBlock?.Invoke();
        if (d.Tier != "warp") AIWarpRuntime.ReleaseCompletedApproach();
        if (d.Tier == "warp")
        {
            AIWarpRuntime.Apply(server, player, now, row, run.St);
            return;
        }
        if (d.Blocked) { GatherScriptBlocked(server, player, now, d); return; }
        if (d.Replan)
        {
            run.UpperCalls++;
            string reason = run.St.FinalizeReplanReason(d);
            var ev = AIGoals.BoatBlockEvent?.Invoke(server, player, reason) ?? EventRecord.ReplanGatherScriptStall(reason, AIStallText.SplitTargets(run.Blocked), S._gatherFacts);
            AIPlayerSpikeMod.Log($"SCRIPT-REPLAN #{run.UpperCalls} (decision #{run.Id}): {AIReportEvents.RenderEvent(ev, 0, 0)}");
            try { AIPlanner.RequestReplan(server, player, ev); } catch (Exception e) { AIPlayerSpikeMod.LogError("gather script: re-plan request failed", e); }
        }
        if (c == null)
        {
            if (d.Rule == StepScriptState.RuleDangerWait) StopSkillForDangerWait(server, player, now);
            if (d.BagFull) StopStandingTravel(server, player, now);
            // nothing to pick and nothing running: stand until the next look (the wait setting), then look again
            _retryAt = now + Settings().waitSeconds; _needCall = true; _needReason = "채집 스크립트: 고를 것이 없어 다시 살핌";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        run.ApplyPick(server, player, now, c, row, d.Rule);
    }

    private static bool TravelStands() => AIBody.Current is TravelSkill ts && (ts.Halted || ts.WaitingForExit);

    // a full bag picks no exit, so a travel that stands for one never ends by itself and the bag's sort, which starts only with
    // nothing running, never starts: the travel ends here. A walk or a dig on its way ends by itself first
    private static void StopStandingTravel(World server, Entity player, float now)
    {
        if (!TravelStands()) return;
        _applying = true;
        try { AIBody.Stop(server, player, now, "가방이 가득 차 출구를 고르지 않음", hard: false); }
        finally { _applying = false; }
    }

    // R5t / R5g: the gather step ends blocked (the goal checked first: a step just done is not ended blocked).
    private static void GatherScriptBlocked(World server, Entity player, float now, GatherPick d)
    {
        AIGoals.CheckSoon();
        if (AIGoals.CheckDone(server, player, now)) return;
        StepWhy kind = d.BlockWhy == StepWhy.NothingToDo ? StepWhy.NothingToDo : StepWhy.ToolWeak;
        string why;
        List<string> rel;
        if (d.HoeMissing)
        {
            if (AIHoeFloor.HasWorkingHoe(server, player))
            {
                AIPlayerSpikeMod.Log("SCRIPT-BLOCKED skipped: working hoe available now area=gather");
                _needCall = true; _needReason = "채집 스크립트: 지금 괭이가 있어 다시 살핌";
                return;
            }
            kind = StepWhy.NoItem;
            why = AIToolFacts.Missing(server, player, ToolKind.Hoe, out rel);
        }
        else if (kind == StepWhy.NothingToDo)
        {
            why = string.IsNullOrEmpty(d.Why) ? "시야 안에 치울 무덤이나 떨어진 묘비석이 없음 — 탐험으로 찾을 수 없는 대상이라 중단" : d.Why;
            rel = Goal.item != ObjectID.None ? new List<string> { Goal.item.ToString() } : new List<string>();
        }
        else
        {
            why = AIToolFacts.MiningShort(server, player, _toolShortRed, out rel, out int haveGross);
            if (haveGross > _toolShortRed)
            {
                // the tool now breaks the wall the build counted (a tool taken or mended since): no block, look again
                AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED skipped: planned damage {haveGross} > reduction {_toolShortRed} now area=gather");
                _needCall = true; _needReason = "채집 스크립트: 지금 도구로 캘 수 있어 다시 살핌";
                return;
            }
        }
        string shortItem = rel.Count > 0 ? rel[0] : Goal.item.ToString();
        int againN = AIPlanner.BlockedAgain(shortItem, now);
        string again = BlockRepeat.Phrase(againN);
        AIPlayerSpikeMod.Log($"SCRIPT-BLOCKED step='{Goal.Text}' why='{why}{(again != null ? " · " + again : "")}' recheck=none area=gather");
        AIGoals.EndBlocked(server, player, now, why, kind, againN, again, false, rel);
    }
}
