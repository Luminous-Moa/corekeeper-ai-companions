// AIBrain candidate build pipeline, menu composition, filtering, goal refinement and view reachability.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public int _buildFails;
        public string _buildFailType = "";
        public string _buildFailFrame = "";
        public float _buildRetryAt;
        public int _exploreOptions;
        public string _exploreFrontierNote = "";
        public string _skippedNote = "";
        public readonly List<string> _skippedCandidates = new List<string>();
        public string _gatherFacts = "";
        public List<ObjectID> _wantedNow = new List<ObjectID>();
        public Dictionary<ObjectID, ObjectID> _prepForNow = new Dictionary<ObjectID, ObjectID>();
        public bool _foodNeedNow;
    }

    private static string _blockNote => S._blockNote;

    // Writes the blocked-target list and its joined note together.
    internal static void SetBlockNote(string note)
    {
        S._blockedTargets.Clear();
        if (!string.IsNullOrEmpty(note)) S._blockedTargets.AddRange(AIStallText.SplitTargets(note));
        S._blockNote = note ?? "";
    }
    internal static void SetBlockNote(IReadOnlyList<string> blocks)
    {
        S._blockedTargets.Clear();
        if (blocks != null)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                string t = (blocks[i] ?? "").Trim();
                if (t.Length > 0) S._blockedTargets.Add(t);
            }
        }
        S._blockNote = S._blockedTargets.Count == 0 ? "" : string.Join(" / ", S._blockedTargets);
    }

    internal static bool _inCombat { get => S._inCombat; set => S._inCombat = value; }

    private static bool CloseFight(AIObservation o) => o.enemies.Exists(x => x.dist <= 4.5f && !AIEdge.LastAssessedCannotCome(x.entity)) || o.enemies.FindAll(x => x.dist <= 6f && !AIEdge.LastAssessedCannotCome(x.entity)).Count >= 2;
    internal static string Trim(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";

    // Ore overlay tile -> dropped object, via the same tile→object map the game uses (null when unknown).
    internal static bool TryOreObject(World server, int tileset, out ObjectID obj)
    {
        obj = ObjectID.None;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileWithTilesetToObjectDataMapCD>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var lookup = q.GetSingleton<TileWithTilesetToObjectDataMapCD>().lookup;
                if (lookup.TryGetValue((TileType.ore, (Tileset)tileset), out ObjectDataCD od)) { obj = od.objectID; return true; }
            }
        }
        catch { }
        return false;
    }

    private static void BuildFailed(World server, Entity player, Exception e)
    {
        var s = S;
        s._buildRetryAt = _retryAt;
        if (StepScriptHasPendingPick()) StepScriptDropPicks("preparation failed");
        s._buildFails++;
        s._buildFailType = e.GetType().Name;
        s._buildFailFrame = AIBuildFallback.FirstModFrame(e.StackTrace);
        string why = AIBuildFallback.Short(s._buildFailType, s._buildFailFrame);
        AIPlayerSpikeMod.Log($"BRAIN: choice build failed {s._buildFails} in a row ({why})");
        if (!AIBuildFallback.Report(s._buildFails)) return;
        string ev = AIBuildFallback.Event(s._buildFails, s._buildFailType, s._buildFailFrame);
        try { AIPlanner.AddBuildFallbackEvent(server, player, s._buildFails, s._buildFailType, s._buildFailFrame); } catch (Exception x) { AIPlayerSpikeMod.LogError("brain: build-failure event failed", x); }
        AIPlayerSpikeMod.Reply("AI " + ev, ChatKind.Error);
    }

    private static void ResetBuildFailures()
    {
        var s = S;
        // Other scripts can replace the shared retry deadline.
        if (s._buildFails > 0 && _retryAt == s._buildRetryAt) _retryAt = 0f;
        s._buildRetryAt = 0f;
        s._buildFails = 0;
        s._buildFailType = "";
        s._buildFailFrame = "";
    }

    private static void BuildFinished()
    {
        var s = S;
        if (s._buildFails > 0) AIPlayerSpikeMod.Log($"BRAIN: choice build finished after {s._buildFails} failed in a row ({AIBuildFallback.Short(s._buildFailType, s._buildFailFrame)})");
        ResetBuildFailures();
    }

    private static IEnumerable<int> BuildCandidateSteps(World server, Entity player, AIObservation o, bool breachCall, Action<List<AICandidate>> complete)
    {
        if (_buildingJob != null) _buildingJob.FarmBox = null;
        if (_buildingJob != null) _buildingJob.MaintBox = null;
        if (_buildingJob != null) _buildingJob.FollowHost = default;
        var b = PrepareCandidateBuild(server, player, o, breachCall);
        yield return R2Split;   // 모드성능2 R2: Prep() was one block (cand.prep, live-4 start:observe>cands:sync2): its four parts in the old order
        using (AIFrameProf.S("cand.prep.goal")) b.PrepGoal();   // 모드성능2 R2
        yield return R2Split;   // 모드성능2 R2
        using (AIFrameProf.S("cand.prep.edge")) b.PrepEdge();   // 모드성능2 R2
        yield return R2Split;   // 모드성능2 R2
        using (AIFrameProf.S("cand.prep.hold")) b.PrepHold();   // 모드성능2 R2
        List<AICandidate> candidates = null;
        foreach (var step in CollectCandidateSteps(b, result => candidates = result)) yield return step;
        AIFrameProf.Phase = "cands:after";
        using (AIFrameProf.S("cand.compose.view")) AITravel.ObserveView(server, player);   // 모드성능2 R2: Compose's first call, ahead (at most every 0.5 s: Compose's own call then returns at once)
        yield return R2Split;   // 모드성능2 R2: the view scan (and its 10 s save) | the area analysis, the verdicts and the exit choices (one piece: one map)
        int travelFrom = candidates.Count;
        using (AIFrameProf.S("cand.compose.travel")) AITravel.Compose(server, player, o, candidates);   // 모드성능2 R2: ComposeCandidateMenus' first line, moved here unchanged
        if (candidates.Count > travelFrom)
        {
            var addedTiles = new List<(string key, int x, int y)>(candidates.Count - travelFrom);
            for (int i = travelFrom; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c.hasTile) addedTiles.Add((c.key, c.tile.x, c.tile.y));
            }
            AICandidateAssembler.OfferTiles(addedTiles, S._offerTiles, checkCap: false);
            List<string> travelSkipped;
            using (AIFrameProf.S("cand.compose.mark"))
                travelSkipped = AIWayLayer.Choices.MarkAdded(candidates, travelFrom, StepScriptInCharge());
            if (travelSkipped.Count > 0)
            {
                S._skippedCandidates.AddRange(travelSkipped);
                string more = string.Join("; ", travelSkipped);
                S._skippedNote = string.IsNullOrEmpty(S._skippedNote) ? more : S._skippedNote + "; " + more;
                AIPlayerSpikeMod.Log($"BRAIN: left out by the failure memory (travel): {more}");
            }
        }
        yield return R2Split;   // 모드성능2 R2: the travel compose | the rest of compose and the filter (both read the open menus: one piece)
        using (AIFrameProf.S("cand.compose")) candidates = ComposeCandidateMenus(server, player, o, b, candidates);   // 모드성능2 R0: compose / filter / finish apart
        // Sliced route/edge/explosive inspection for newly added late dig rows only.
        if (_buildingJob?.FarmBox?.LateDigs.Count > 0)
            foreach (var step in InspectLateDigSteps(server, player, _buildingJob.FarmBox.LateDigs)) yield return step;
        if (_buildingJob?.MaintBox?.LateDigs.Count > 0)
            foreach (var step in InspectLateDigSteps(server, player, _buildingJob.MaintBox.LateDigs)) yield return step;
        candidates = FilterCandidateChoices(server, player, candidates);

        yield return R2Split;
        using (AIFrameProf.S("cand.finish")) FinishCandidateChoices(o, b, candidates);
        complete(candidates);
    }

    // Invalidate a split build if combat, test control or the owning script changes.
    private static long R2Sig(Preparation job)   // 모드성능2 R2
    {   // 모드성능2 R2
        long sig = (AICombatChoices.On ? 1L : 0) | (S._inCombat ? 2L : 0) | (AITestControl.Held ? 32L : 0);   // 모드성능2 R2
        for (int i = 0; i < _stepAreas.Length; i++) if (_stepAreas[i].InCharge()) sig |= 64L << i;   // 모드성능2 R2
        return sig;   // 모드성능2 R2
    }   // 모드성능2 R2
    private static CandBuild PrepareCandidateBuild(World server, Entity player, AIObservation o, bool breachCall)
    {
        AILife.ObserveContext(server, player);
        UpdateDestApproach(server, player, o);
        NoProgressBegin(server, player);   // 반복오류 2026-11-11: this build's no-progress verdict (order, marks, the dig-out way)
        AIBase.BeginNeeds();   // this build's chest needs start empty
        AIInventory.AreaRepWalks.Clear();
        // 상자 트리 재설계 (사용자 결정 2026-11-10): the chest open mode is gone — a chest errand opens and closes its chest itself
        // 3-지연.md: the parts before the first yield run in one preparation step; each is a frame-profiler section, and
        // AIFrameProf.Phase names the step group a slow step belongs to
        AIFrameProf.Phase = "cands:sync";
        CandBuild b;
        // 6-끊김수정.md: a yield between these sections (each 3-25 ms in the retest2 run; together one 40-75 ms step) lets
        // the scheduler's frame budget split them; the observation, the build and its batch are the same across them
        using (AIFrameProf.S("cand.new")) b = new CandBuild(server, player, o, breachCall);
        using (AIFrameProf.S("cand.prep")) b.Prep();
        return b;
    }

    private static IEnumerable<int> CollectCandidateSteps(CandBuild b, Action<List<AICandidate>> complete)
    {
        AIFrameProf.Phase = "cands:sync2"; yield return 1;
        using (AIFrameProf.S("cand.continue")) b.Continue();
        yield return R2Split;   // 모드성능2 R2: live-4 cands:sync2>cands:sync3 (the running action | the enemies, each enemy its own piece)
        foreach (var step in TimedSteps(b.EnemiesSteps(), "cand.enemies")) yield return step;
        AIFrameProf.Phase = "cands:sync3";
        yield return R2Split;
        foreach (var step in TimedSteps(b.CombatRetreatAhead(), "cand.combat")) yield return step;
        yield return R2Split;
        using (AIFrameProf.S("cand.combat")) b.RetreatOptions();
        using (AIFrameProf.S("cand.combat")) b.CombatAwayFarForPolicy();
        using (AIFrameProf.S("cand.healing")) b.Healing();
        yield return R2Split;
        using (AIFrameProf.S("cand.food")) b.Food();
        AIFrameProf.Phase = "cands:walls"; yield return 1;
        using (AIFrameProf.S("cand.walls")) b.Walls();
        AIFrameProf.Phase = "cands:digore";
        foreach (var step in b.DigOreSteps()) yield return step;
        AIFrameProf.Phase = "cands:breakables";
        foreach (var step in b.BreakablesSteps()) yield return step;
        using (AIFrameProf.S("cand.roots")) b.Roots();
        using (AIFrameProf.S("cand.natfloors")) b.NaturalFloors();
        AIFrameProf.Phase = "cands:memores";
        foreach (var step in b.RememberedOresSteps()) yield return step;
        AIFrameProf.Phase = "cands:items";
        foreach (var step in b.ItemsSteps()) yield return step;
        AIFrameProf.Phase = "cands:follow";
        foreach (var step in b.FollowSteps()) yield return step;
        yield return R2Split;
        AIFrameProf.Phase = "cands:explore";
        foreach (var step in b.ExploreSteps()) yield return step;
        AIFrameProf.Phase = "cands:routes";
        foreach (var step in b.PreparePublishedRoutes()) yield return step;
        AIFrameProf.Phase = "cands:assemble";
        foreach (var step in b.AssembleSteps(complete)) yield return step;
    }

    private static List<AICandidate> ComposeCandidateMenus(World server, Entity player, AIObservation o, CandBuild b, List<AICandidate> candidates)
    {
        AIGathering.AddCandidates(server, player, o, candidates);
        MarkPathBlockers(candidates);
        AIExpedition.ExtraGoalItems.Clear();
        try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (!x.Filled) AIExpedition.ExtraGoalItems.Add(x.Item); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: extra goals failed", e); }
        AIExpedition.KeepGoalDirect = StepScriptKeepGoalDirect();
        try { using (AIFrameProf.S("cand.compose.exped")) candidates = AIExpedition.Compose(server, player, o, candidates, _building?.Query, AIBody.Current is TravelSkill run && run.Moving); }
        finally { AIExpedition.KeepGoalDirect = false; }
        if (_buildingJob != null) _buildingJob.ChestBlocks = Goal.kind == GoalKind.Store || Goal.kind == GoalKind.Take ? new ChestBlocks() : null;
        candidates = InventoryChoiceSurface(server, player, o, candidates);
        if (CraftScriptInCharge) CraftScriptLoad(server, player, o, candidates);
        ClearDestApproachChestPin();
        StepScriptLoad(server, player, o, b, candidates);
        return candidates;
    }

    private static List<AICandidate> FilterCandidateChoices(World server, Entity player, List<AICandidate> candidates)
    {
        using var section = AIFrameProf.S("cand.filter");
        candidates = RefineForGoal(server, player, candidates);
        candidates = InstantDoneHold(server, player, candidates);
        if (AIFieldChoices.ListGoal(Goal.kind))
            AIFieldChoices.WayBeforeGather(candidates, c => c.progress && (c.kind == "store" || c.kind == "take" || c.kind == "inventory"),
                c => Array.IndexOf(AIFieldChoices.GatherKinds, c.kind ?? "") >= 0);
        candidates = AvoidZones(server, player, candidates);
        return candidates;
    }

    private static void FinishCandidateChoices(AIObservation o, CandBuild b, List<AICandidate> candidates)
    {
        // D15: a waiting corridor run's exits come right after the combat options and "continue"
        // 가방상자 실기5 검수 B-1: the goal chest's direct errand first (the last word on its place), then the exits behind it
        AIFieldChoices.LeadAfterCombat(candidates, AIInventoryMenu.IsGoalChestDirect, c => AIFieldChoices.IsCombat(c.kind, c.key) || c.combatHeal);
        AIFieldChoices.ExitsFirst(candidates, c => AIFieldChoices.IsExitChoice(c.kind, c.key), c => AIFieldChoices.IsCombat(c.kind, c.key) || c.combatHeal || c.kind == "continue" || AIInventoryMenu.IsGoalChestDirect(c));
        ExploreArrange(candidates);   // 탐험 지도 판정: new exits → dig choices of the map verdict → known exits
        // 반복오류 2026-11-11: a stalled window sends the repeated choices to the end and, for an exploration /
        // movement goal, brings the dig-out way to the front (order only)
        NoProgressSurface(candidates);
        AIExpedition.ChoicesSent();   // D17: hand off repeated execution failures after the final choice surface
        RefreshExploreFacts(candidates, b.GatherOre, b.WantExplore, b.CanMine, b.GatherFactsBase);
    }

    private static void RefreshExploreFacts(List<AICandidate> candidates, bool gatherOre, bool wantExplore, bool canMine, List<string> gatherFactsBase)
    {
        _exploreOptions = CountExploreOptions(candidates, out bool hasWalkExplore);
        if (gatherOre)
        {
            bool travelRunning = AIBody.Current is TravelSkill ts && ts.Status == SkillStatus.Running;
            var facts = gatherFactsBase != null ? new List<string>(gatherFactsBase) : new List<string>();
            facts.Add(AITravelRules.GatherExploreFact(wantExplore, travelRunning, _exploreOptions, canMine, hasWalkExplore));
            S._gatherFacts = string.Join(", ", facts);
        }
        else S._gatherFacts = "";
    }

    private static int CountExploreOptions(List<AICandidate> candidates, out bool hasWalkExplore)
    {
        int count = 0;
        hasWalkExplore = false;
        if (candidates == null) return 0;
        foreach (var c in candidates)
        {
            if (c.kind == "explore" || c.kind == "travel_turn")
            {
                count++;
                hasWalkExplore = true;
            }
            else if (c.kind == "dig" && (c.exploreDig != 0 || c.digOut))
            {
                count++;
            }
        }
        return count;
    }

    // Returns true if a single candidate would be removed by active avoid zones.
    internal static bool IsAvoidZoneBlocked(World server, Entity player, AICandidate c)
    {
        if (c == null || server == null || player == Entity.Null) return false;
        try
        {
            var zones = AIPlanner.AvoidZonesNow();
            if (zones.Count == 0) return false;
            float3 pos = AIBody.Pos(server, player);
            bool destStep = MoveRunState.IsDest(Goal.kind) || Goal.kind == GoalKind.Follow;
            var plans = _building?.Plans;
            bool trapped = _building != null && _building.Trapped;
            bool followMateInView = Goal.kind == GoalKind.Follow && _buildingJob != null
                && _buildingJob.FollowHost.Known && _buildingJob.FollowHost.Visible && _buildingJob.FollowHost.Alive;
            bool headedGrave = c.kind == "grave" && (c.progress || AIPlanner.IsMyEscortGrave(c.tile.x, c.tile.y) || followMateInView);
            var row = new AvoidRow { kind = c.kind ?? "", label = c.targetLabel ?? "", hasTile = c.hasTile, x = c.tile.x, y = c.tile.y, progress = c.progress, headedGrave = headedGrave };
            var route = AvoidCandidateRoute(c, plans, trapped);
            if (route != null) row.route = route;
            var rows = new List<AvoidRow>(1) { row };
            AIAvoidRules.Apply(rows, zones, pos.x, pos.z, destStep);
            return rows[0].removed;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: single avoid-zone check failed", e); return false; }
    }

    // Filters move and goal candidates against active avoid zones using current position and planned routes.
    private static List<AICandidate> AvoidZones(World server, Entity player, List<AICandidate> candidates)
    {
        try
        {
            var zones = AIPlanner.AvoidZonesNow();
            if (zones.Count == 0) return candidates;
            float3 pos = AIBody.Pos(server, player);
            bool destStep = MoveRunState.IsDest(Goal.kind) || Goal.kind == GoalKind.Follow;
            var plans = _building?.Plans;
            bool trapped = _building != null && _building.Trapped;
            bool followMateInView = Goal.kind == GoalKind.Follow && _buildingJob != null
                && _buildingJob.FollowHost.Known && _buildingJob.FollowHost.Visible && _buildingJob.FollowHost.Alive;
            var rows = new List<AvoidRow>(candidates.Count);
            foreach (var c in candidates)
            {
                bool headedGrave = c.kind == "grave" && (c.progress || AIPlanner.IsMyEscortGrave(c.tile.x, c.tile.y) || followMateInView);
                rows.Add(new AvoidRow { kind = c.kind ?? "", label = c.targetLabel ?? "", hasTile = c.hasTile, x = c.tile.x, y = c.tile.y, progress = c.progress, headedGrave = headedGrave });
                var route = AvoidCandidateRoute(c, plans, trapped);
                if (route != null) rows[rows.Count - 1].route = route;
            }
            string log = AIAvoidRules.Apply(rows, zones, pos.x, pos.z, destStep);
            if (log == "") return candidates;
            var kept = new List<AICandidate>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (rows[i].removed) continue;
                kept.Add(candidates[i]);
            }
            AIPlayerSpikeMod.Log($"BRAIN: {log}");
            return kept;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: avoid-zone refinement failed", e); return candidates; }
    }

    private static List<(int x, int y)> AvoidCandidateRoute(AICandidate c, Dictionary<long, (float at, int2 from, TunnelPlan plan, string why, int mapRev)> plans, bool trapped)
    {
        if (c == null || !c.hasTile || plans == null) return null;
        TunnelPlan tp = null;
        if (c.digBlind)
        {
            TryBlindCachedPlan(plans, c.tile, trapped, out tp, c.digMaxFills);
        }
        else if (c.kind == "dig")
        {
            long key = ((long)c.tile.x << 32) ^ (uint)c.tile.y;
            if (c.digWalkOnly && plans.TryGetValue(PlanKey(c.tile, PlanPolicy.WalkOnly), out var walkP) && walkP.plan != null) tp = walkP.plan;
            else if (c.digAvoidExplosive && plans.TryGetValue(NoExplosiveKey(key), out var round) && round.plan != null) tp = round.plan;
            else if (plans.TryGetValue(key, out var planned) && planned.plan != null) tp = planned.plan;
        }
        if (tp == null || tp.path == null || tp.path.Count < 2) return null;
        var pts = new List<(int x, int y)>(tp.path.Count);
        for (int i = 0; i < tp.path.Count; i++) pts.Add((tp.path[i].x, tp.path[i].y));
        return pts;
    }

    // The goal as the field refinement sees it (RefineForGoal).
    private static FieldGoal FieldGoalNow(World server, Entity player)
    {
        // 반복오류 B: the step's item counts for the gathering rule only when having it completes the step (AIFieldChoices.GoalItemGathered)
        var g = new FieldGoal { kind = Goal.kind, item = Goal.IsReal && Goal.item != ObjectID.None ? AIFieldChoices.GoalItemFor(Goal.kind, Goal.item.ToString()) : "",
            foodNeed = S._foodNeedNow };
        foreach (var w in S._wantedNow) g.wanted.Add(w.ToString());
        foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (!x.Filled) g.extra.Add((x.Item, x.Have, x.Count));
        foreach (var h in AIExpedition.HiddenVisibleItems) g.hiddenVisible.Add(h);   // review 고칠 것-1
        return g;
    }

    // 2026-11-08 목표 계층 2단계 (AIFieldChoices): with a goal, gathering that gives neither the step's items nor an unfilled
    // secondary goal (nor food while hungry with none in the bag) and "wait" beside other body work are left out; the kept
    // gathering says which goal it serves. The rule is Core (core-tests FC); this maps the candidates to it.
    private static List<AICandidate> RefineForGoal(World server, Entity player, List<AICandidate> candidates)
    {
        try
        {
            var g = FieldGoalNow(server, player);
            var fl = new List<FieldChoice>(candidates.Count);
            foreach (var c in candidates)
            {
                // review 막음-2: products from what the builder knows (gives), then group resources, then the item / product
                bool remembered = (c.targetLabel ?? "").StartsWith(AIFieldChoices.RememberedOreLabel);
                bool visibleGoalWalk = c.kind == "dig" && (c.targetLabel ?? "").StartsWith("보이는 채집 대상 ");
                List<string> gives = c.gives?.ConvertAll(x => x.ToString());
                List<string> res = null;
                if (c.resources != null && c.resources.Length > 0)
                {
                    res = new List<string>();
                    foreach (var r in c.resources) { string it = r.Split('@')[0]; if (AIGoals.TryItemPublic(it, out ObjectID rid, out _) && !res.Contains(rid.ToString())) res.Add(rid.ToString()); }
                }
                string single = "";
                if ((gives == null || gives.Count == 0) && (res == null || res.Count == 0) && (Array.IndexOf(AIFieldChoices.GatherKinds, c.kind ?? "") >= 0 || remembered))
                {
                    ObjectID id = c.itemId;
                    if (id == ObjectID.None && c.kind != "dig") { try { id = AIGathering.ProductOf(server, c); } catch { } }
                    single = id == ObjectID.None ? "" : id.ToString();
                }
                fl.Add(AIFieldChoices.Describe(c.kind, c.key, remembered, visibleGoalWalk, gives, res, single, c.progress, c.hungerFood,
                    p => { try { return AIGoals.TryItemPublic(p, out ObjectID pid, out _) && AIFood.HungerAdd(server, pid, 0) > 0; } catch { return false; } }));
                fl[fl.Count - 1].blocker = c.pathBlocker;   // D16
            }
            GatherHandOffMark(server, player, candidates, fl);   // 채집결함고침 2 (실기 15 Q2): the off-goal ore rows Compose kept direct for Q2 are not left out here
            string removed = AIFieldChoices.Refine(fl, g);
            var kept = new List<AICandidate>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++) if (!fl[i].removed) kept.Add(candidates[i]);
            if (removed != "") AIPlayerSpikeMod.Log($"BRAIN: goal choices ({Goal.kind} {g.item}) left out: {removed}");
            return kept;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: goal choice refinement failed", e); return candidates; }
    }

    // The inventory rows of the choice surface. The ordinary per-item inventory / store / take rows are left out (life-bound
    // rows and the stored chest's take stay), then the store / take goal's first chest errand is added.
    private static List<AICandidate> InventoryChoiceSurface(World server, Entity player, AIObservation observation, List<AICandidate> ordinary)
    {
        using var section = AIFrameProf.S("cand.compose.inv");   // 모드성능2 R0
        AIBase.SealNeeds();   // what this build's features wanted from chests is said on the chest errand rows
        ordinary.RemoveAll(c =>
            (c.life == null && (c.kind == "inventory" || c.kind == "store" || c.kind == "take" && c.targetLabel != AIChestSort.StoredChestTakeLabel))
            || (c.kind == "inventory" && c.inventory != null && (c.inventory.mode == "errand_store" || c.inventory.mode == "errand_take")));
        int2? chestPin = PeekDestApproachChestPin(AIGoals.GoalRevision, out int2 pinTile) ? pinTile : (int2?)null;
        if (chestPin.HasValue) AIInventoryMenu.SetNextPreferredChest(chestPin);
        AICandidate first;
        try { first = AIInventoryMenu.GoalChestFirst(server, player, observation, AIBody.Current?.Key ?? "", _buildingJob?.ChestBlocks); }
        finally { if (chestPin.HasValue) AIInventoryMenu.SetNextPreferredChest(null); }
        if (first == null) return ordinary;
        // the goal chest's direct errand (added behind the build's failure marks): asked as named, never left out
        AIWayLayer.Choices.AskNamed(first.kind, first.key);
        ordinary.Add(first);
        // the goal chest's direct errand leads the choices, after the combat options
        AIFieldChoices.LeadAfterCombat(ordinary, AIInventoryMenu.IsGoalChestDirect, c => AIFieldChoices.IsCombat(c.kind, c.key) || c.combatHeal);
        return ordinary;
    }

    // Walkable tiles in view connected to the AI's tile (objects such as doors are not seen by this flood).
    // Objects with a collider (the core, wires, plants, stations) block their footprint tiles (AIObjects).
    // BFS steps from the AI's tile for every tile of the last ReachableInView (walk length of an in-view walk target)
    private static Dictionary<int2, int> _reachDist => BC._reachDist;
    private static HashSet<int2> ReachableInView(AITileReader tr, AIObservation o, int2 me, HashSet<int2> objBlocked)
        => AIWayLayer.Cell.ReachInView(tr, o.pos, me, objBlocked, _reachDist);

    private static HashSet<(int x, int y)> ReachableInViewDoors(AITileReader tr, AIObservation o, int2 me, HashSet<int2> objBlocked)
        => AIWayLayer.Cell.ReachInViewDoors(tr, o.pos, me, objBlocked);
}
