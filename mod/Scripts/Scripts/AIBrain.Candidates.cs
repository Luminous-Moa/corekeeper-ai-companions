// Candidate collection and assembly for one incremental preparation.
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
        public readonly Dictionary<string, (int x, int y)> _offerTiles = new Dictionary<string, (int, int)>();
        public readonly List<(int x, int y)> _pathBlockers = new List<(int, int)>();
        public string _pathBlockerGoal = "";
        public int _toolShortRed;
        public bool _hoeShort;
        public bool _nonExploreGoal;
        public int _nonExploreGoalRev = -1;
        public bool _nonExploreVisible;
        public string _blockNote = "";
        public readonly List<string> _blockedTargets = new List<string>();
        public string _blockLogged = "";
        public readonly Dictionary<long, (float at, int2 from, TunnelPlan plan, string why, int mapRev)> _plans = new Dictionary<long, (float, int2, TunnelPlan, string, int)>();
        public readonly Dictionary<long, bool> _planUnseen = new Dictionary<long, bool>();
        public int _planDamage = -1;
        public float _planDamageLogAt = -999f;
        public int _planDamageFlips;
    }

    // 제작대-놓기 검수 E3: one target's cached route (a dig stopped on edge walls a replan found)
    internal static void ForgetPlan(int2 target)
    {
        long k = ((long)target.x << 32) ^ (uint)target.y;
        S._plans.Remove(k); S._plans.Remove(WalkOnlyKey(k));   // 검수 F1: the walk-only plan too
        S._planUnseen.Remove(k); S._planUnseen.Remove(WalkOnlyKey(k));
    }

    internal static bool IsWantedNow(ObjectID id) =>
        id != ObjectID.None && S._wantedNow != null && S._wantedNow.Contains(id);

    internal static void AddCommonControls(List<AICandidate> list, AILiveWorld w)
    {
        bool running = w.B(AIWorldKeys.Common.SkillOn);
        if (running)
        {
            int run = w.I(AIWorldKeys.Common.SkillRun);
            list.Add(new AICandidate { kind = "stop_action", key = "control:stop:" + run, run = run, value = "stop_action" });
        }
        else if (!w.B(AIWorldKeys.Common.GoalReal) && !list.Exists(c => c.kind == "stop_action"))
            list.Add(new AICandidate { kind = "stop_action", key = "control:stop", value = "stop_action" });   // nothing runs: the stop row is kept (Q096)
    }

    internal static void NoteMoveRoute(int2 target, List<int2> stands, bool reached)
    {
        if (reached) { AIBoat.ClearBlock(); return; }
        if (_building == null) return;
        bool Sea(int2 t) => _building.PlanBlock.TryGetValue(PlanKey(t, PlanPolicy.Plain), out var kind)
            && kind == AITunnelSearch.PlanBlockKind.SeaNeedsBoat;
        if (Sea(target) || stands != null && stands.Exists(Sea)) AIBoat.NoteBlock(target);
    }

    // D16: the single mine / break / root choices on a cell blocking the goal's failed way (FollowSteps found them) say so
    // and stay direct (not moved into the gather/move list) and are never left out by the goal refinement
    // (FieldChoice.blocker). A gather group is not marked (검수 작은 것 4: it mines every same-kind cell on screen).
    internal static void MarkPathBlockers(List<AICandidate> candidates)
    {
        var b = S._pathBlockers;
        if (b.Count == 0) return;
        foreach (var c in candidates)
        {
            if (!AIFieldChoices.BlockerKind(c.kind)) continue;
            int i = AIFieldChoices.BlockerIndex(b, c.tile.x, c.tile.y);
            if (i <= 0) continue;
            c.pathBlocker = true;
        }
        b.Clear();
    }

    private sealed partial class CandBuild
    {
        World server; Entity player; AIObservation o;
        readonly bool breachCall;
        AITileReader tr; AISkill cur; string curKey; int est; string estNote; int2 me; HashSet<int2> reach;
        HashSet<(int x, int y)> doorReach;   // 이동 문 고침 M1b (DoorReachable)
        List<AICandidate> lCraft; List<ObjectID> wanted; bool canMine, canFight, canRoot, canBreak; string noMine, noFight, noRoot, noBreak;
        bool gatherOre; ObjectID wantedFirst; ObjectID gatherGoalItem; bool nonExploreGoal; bool nonExploreVisible; List<string> blocks; int toolRed; bool hoeShort; List<string> guardBlocks = new List<string>();
        List<AICandidate> lCont, lFollow, lMine, lDig, lRemember, lItem, lDigExplore, lOther, lCombat, lLife;
        List<SeenPlayer> mates;
        FollowHostState _followHost;
        bool inCombat; bool foodNeed; List<(float d, int2 p, ObjectID what, bool goal, bool main, bool isOre)> digOre; HashSet<AICandidate> foodPicks = new HashSet<AICandidate>();
        bool wantExplore; List<string> gfacts = new List<string>();
        internal bool GatherOre => gatherOre;
        internal bool WantExplore => wantExplore;
        internal bool CanMine => canMine;
        internal List<string> GatherFactsBase => gfacts;
        readonly ExpeditionQuery query = AIExpedition.BeginBuild();
        // A target whose way is planned later: what CompleteRoute needs to say it
        private sealed class DeferredRoute
        {
            public string Key;
            public int2 Target;
            public string Label;       // the dig choice's target label
            public bool Remembered;    // a remembered ore (Ore); else a wall in view (Goal, Main, GoalWord)
            public AIMemory.Ore Ore;
            public bool Goal, Main;    // the wall is a goal item; it is the main step's
            public string GoalWord;    // the goal's word for the wall ("" when it is no goal item)
        }
        readonly List<DeferredRoute> deferredRoutes = new List<DeferredRoute>();
        // Asked for every registered target, so the lists are read by loops (no delegate per ask)
        private bool DirectRoute(string key)
        {
            if (HasKey(lCraft, key) || HasKey(lEdge, key) || HasKey(lCont, key) || (lLife != null && HasKey(lLife, key)) || HasKey(lCombat, key)) return true;
            foreach (var c in lDig) if (c.key == key && (c.entity != Entity.Null || c.life != null)) return true;
            return false;
        }
        private static bool HasKey(List<AICandidate> list, string key)
        {
            foreach (var c in list) if (c.key == key) return true;
            return false;
        }
        // label: the target's line in the catalog
        private void DeferRoute(DeferredRoute route, string label, bool pending = true)
        {
            string key = route.Key;
            if (DirectRoute(key)) return;
            deferredRoutes.Add(route);
            query.Add(key, "travel", "dig", route.Target.x, route.Target.y, label, route);
            if (pending) query.MarkDeferred(key);
        }
        // The goal's items with their word — the step's item, its missing materials, unfilled secondary goals
        public const int GoalRoutePlans = 4;
        private Dictionary<string, string> GoalRoles()
        {
            var roles = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!Goal.IsReal) return roles;
            if (Goal.item != ObjectID.None && AIFieldChoices.GoalItemGathered(Goal.kind)) roles[Goal.item.ToString()] = "목표 품목";   // 반복오류 B: not the item of a store / place / … step
            if (wanted != null) foreach (var w in wanted) if (w != ObjectID.None && !roles.ContainsKey(w.ToString())) roles[w.ToString()] = "목표 재료";
            try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (!x.Filled && !string.IsNullOrEmpty(x.Item) && !roles.ContainsKey(x.Item)) roles[x.Item] = ExpeditionQuery.SecondaryGoalRole; }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: extra goals for the list failed", e); }
            return roles;
        }
        public IEnumerable<int> PreparePublishedRoutes()
        {
            foreach (var pool in new[] { lMine, lOther, lItem, lDig })
                foreach (var candidate in pool)
                {
                    if (DirectRoute(candidate.key) || candidate.kind == "gather_group" || candidate.entity != Entity.Null) continue;
                    bool gather = candidate.kind == "mine" || candidate.kind == "root" || candidate.kind == "break" || candidate.kind == "pickup" || candidate.kind == "edgepickup" || candidate.kind == "hoe_tile";
                    // 재검수 R3: a catalog-only wall/root is registered with the item it gives (not None)
                    if (gather && candidate.itemId == ObjectID.None) candidate.itemId = AIGathering.ProductOf(server, candidate);
                    if (gather || candidate.kind == "dig")
                        query.Add(candidate.key, gather ? "gather" : "travel", gather ? candidate.itemId.ToString() : candidate.kind,
                            candidate.tile.x, candidate.tile.y, AIExpedition.TargetLabelOf(candidate), candidate,
                            gather ? AIExpedition.SourceKindOf(candidate.kind) : "",
                            gather ? AIExpedition.YieldNamesOf(candidate.gives) : null, candidate.toolShort);
                    yield return 0;
                }
            query.SetGoal(GoalRoles());   // the goal's items
            _building.Query = query;
            // (A) the nearest few deferred ways to the goal's items are planned (a dead end is remembered and left out) — not when
            // a visible target of a goal item is a direct choice already, not for a way planned a moment ago (AIExpedition.PlanCached)
            int CompareGoalRoute(DeferredRoute a, DeferredRoute b)
            {
                bool pa = query.IsPendingMainGoal(a.Key), pb = query.IsPendingMainGoal(b.Key);
                if (pa != pb) return pa ? -1 : 1;
                return math.distancesq((float2)a.Target, (float2)me).CompareTo(math.distancesq((float2)b.Target, (float2)me));
            }
            var goalRoutes = new HashSet<DeferredRoute>();
            bool directGoal = false;
            foreach (var pool in new[] { lMine, lOther, lItem })
                foreach (var c in pool) if (c.progress && query.GoalRole(c.itemId.ToString()) != null) { directGoal = true; break; }
            if (!directGoal)
            {
                var cands = deferredRoutes.FindAll(r => !query.IsExcluded(r.Key) && !AIExpedition.PlanCached(r.Key) && query.GoalItemOf(query.Find(r.Key)) != null);
                cands.Sort(CompareGoalRoute);
                for (int i = 0; i < cands.Count && i < GoalRoutePlans; i++) goalRoutes.Add(cands[i]);
            }
            // 채집 동선 2026-11-11 (user play 1 #123 / #130: beside a goal ore 2.5 tiles away in view the script saw "no visible
            // target" and walked 32 tiles to a remembered one, then back): a walled-in goal target in view is a choice only
            // when its way is planned in this build, and the lines above skip a way planned within FoundSeconds (PlanCached)
            // and every such way while a reachable goal target is a direct choice — so the look right after an action ended
            // often had none of the targets the look before it had. While the script decides, the nearest GoalRoutePlans
            // ways to the goal's items are planned in every build (the same number of plans a build without the memo makes).
            if (AIBrain.GatherScriptInCharge)
            {
                var near = deferredRoutes.FindAll(r => !query.IsExcluded(r.Key) && query.GoalItemOf(query.Find(r.Key)) != null);
                near.Sort(CompareGoalRoute);
                goalRoutes.Clear();
                for (int i = 0; i < near.Count && i < GoalRoutePlans; i++) goalRoutes.Add(near[i]);
            }
            _building.RouteCountHint = goalRoutes.Count;
            foreach (var route in deferredRoutes)
            {
                if (!goalRoutes.Contains(route)) continue;
                foreach (var step in PreparePlan(server, player, route.Target)) yield return step;
                var plan = PlanC(server, player, route.Target, out string why);
                var says = AIWayLayer.Memory.PlanResult(route.Target, plan, route.Key, ref why);
                CompleteRoute(route, says == WayPlanSays.None ? null : plan, why);
                AIExpedition.RouteResult(route.Key, says, why, route.Target.x, route.Target.y, query.Find(route.Key)?.Description, says == WayPlanSays.None && (why ?? "").Contains("도구 부족") ? plan?.toolShortRed ?? AITunnel.LastToolShortRed : 0);   // (A) a dead end leaves the list while it holds
                if (says == WayPlanSays.None) query.ClearDeferred(route.Key);
                else query.MarkEvaluatedFound(route.Key);
                yield return 0;
            }
            if (AIExpedition.TrySuspendedTile(server, player, o.pos, out int2 susTile) && math.cmax(math.abs(susTile - me)) <= AIWindowLeg.Radius)
                foreach (var step in PreparePlan(server, player, susTile)) yield return step;
            foreach (var step in WayRecheckSteps()) yield return step;   // the member's ways not found planned again when its map or best tool moved on (AIBrain.WayRecheck.cs)
        }

        HashSet<int2> objB;
        // review F1 / F4 (2026-11-06): own doors to close (every set) and the base-edge options (after the goal's own)
        List<AICandidate> lDoor = new List<AICandidate>(), lEdge = new List<AICandidate>();

        public CandBuild(World server, Entity player, AIObservation o, bool breachCall) { this.server = server; this.player = player; this.o = o; this.breachCall = breachCall; }

        public void Prep()
        {
            tr = new AITileReader(server);
            cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
            curKey = cur?.Key ?? "";
            // damage with the tool MineSkill will pick (best pick in the hotbar; remembered bonus when not held), not with
            // whatever is in hand now (a sword in hand made every wall look "tool short")
            est = AITunnel.PlannedDamage(server, player, out int eff, out estNote);
            // Another damage estimate: the cached "no way" plans (kept 10 s) are planned again — a better pick may open a way.
            // Found routes stay (they expire within 5 s anyway). Clearing every route here made Claude plan 5-11 routes per
            // decision with almost nothing cached (prep 120-290 ms, 12 of 47 PERF batches over 180 ms, 2026-11-04 막힘-멈춤-정리
            // 2단계): the estimate flips between the live value (pick in hand) and the remembered bonus (sword in hand).
            if (est != S._planDamage)
            {
                var noWay = new List<long>();
                foreach (var kv in S._plans) if (kv.Value.plan == null) noWay.Add(kv.Key);
                foreach (var key in noWay) { S._plans.Remove(key); S._planUnseen.Remove(key); }
                S._planDamageFlips++;
                if (S._planDamage >= 0 && Time.realtimeSinceStartup - S._planDamageLogAt > 10f)
                {
                    S._planDamageLogAt = Time.realtimeSinceStartup;
                    AIPlayerSpikeMod.Log($"BRAIN: planned mining damage {S._planDamage} -> {est} ({estNote}); {noWay.Count} cached no-way plans dropped, {S._plans.Count} found routes kept; changes so far {S._planDamageFlips}");
                }
                S._planDamage = est;
            }
            me = AIEdge.StandTile(server, o.pos);   // live-run fix 2: pressed against a shut door is not "on the door tile"
            var objBlocked = AIObjects.BlockedInView(server, player, out _);
            objB = objBlocked;
            reach = ReachableInView(tr, o, me, objBlocked);
            doorReach = null;   // 이동 문 고침 M1b: the in-view reach through passable doors, made on its first ask in this build (DoorReachable)
        }   // 모드성능2 R2: Prep() ① ends here (the damage estimate, the objects blocked in view, the in-view reach: one piece, read together)
        public void PrepGoal()   // 모드성능2 R2: ② the goal's preparation (WantedItems, the goal features); AIBrain.BuildCandidateSteps calls ② ③ ④ in this order
        {   // 모드성능2 R2
            // what to gather: the gather item, or the missing gatherable materials of a craft goal (preparation path)
            AIBoat.ClearBlock();
            lCraft = null;
            wanted = WantedItems(server, player, out lCraft);
            AIGoalFeatures.AddCandidates(server, player, o, curKey, lCraft, t => Reachable(t) || StandReachable(t));
            WalksAfterTakes(lCraft);   // 가방상자 실기2 [5]: the remembered station's walk after the material takes
            if (Goal.kind == GoalKind.Home && AIBase.BaseStand(server, player, out var stand))
                NoteMoveRoute(stand, null, false);
        }   // 모드성능2 R2
        public void PrepEdge()   // 모드성능2 R2: ③ the base edge's rows
        {   // 모드성능2 R2
            // 코어-안전지대 단계 2: the base edge's actions while a plan is set (chosen by the test command until 단계 4)
            // (단계 3 review F3: what cannot be done now and why goes into the blocked-target notes, guardBlocks -> blocks)
            guardBlocks = new List<string>();
            // (review F4: in their own list lEdge, after the goal's own options; no count quota now removes either)
            void AddEdge(List<AICandidate> add) { foreach (var c in add) if (!lCraft.Exists(x => x.key == c.key) && !lEdge.Exists(x => x.key == c.key)) lEdge.Add(c); }
            // 코어-안전지대 단계 3: keeping the base (repair, a gone door back, pick-up, repair materials; no goal progress, G6)
            if (AIEdge.PlanActive) { try { AddEdge(AIEdge.GuardCandidates(server, player, o, curKey, guardBlocks)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: guard candidates failed", e); } }
            // 기지벽 파고메우기 커밋 3: the base wall cells dug and left open — "기지 벽 (x,y) 메우기" rows (any member's base: no own plan needed)
            try { AddEdge(AIBrain.DigFillRows(server, player, guardBlocks)); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: dig-fill debt rows failed", e); }
        }   // 모드성능2 R2
        public void PrepHold()   // 모드성능2 R2: ④ the doors to close, what the body can hold, the build's lists
        {   // 모드성능2 R2
            // live-run fix 3 / review F1: an own door left open is a close option in every set — with no goal (a
            // self-defence call) and in a close fight too (lDoor; the assembler puts it right after the combat options)
            if (AIEdge.PlanActive || AIEdge.HasMyDoors || AIEdge.HostDoorOwed) { try { lDoor = AIEdge.DoorCloseCandidates(server, o); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: door close candidates failed", e); } }
            // What the body can hold (U.no-pick-full-hotbar): mining, digging through walls and root digging need a pick or
            // an empty hand; attacking and breaking need a weapon or an empty hand. AIBody.HandSlot moves a pick or weapon
            // from the bag, or a hotbar item into the bag, as a player would; when even that is impossible such options are
            // not offered and the reason is in the block note (the stall text and the input say it).
            canMine = AIBody.CanHold(server, player, true, out _, out noMine);
            canFight = AIBody.CanHold(server, player, false, out _, out noFight);
            // 검수 1 s3: a root is cut and an object hit with what RootSkill / BreakSkill take — never a beam weapon (the walls'
            // canMine counts it); with a beam weapon only and no hand slot to free, those options were offered and failed at Start
            canRoot = AIBody.CanHold(server, player, true, out _, out noRoot, wall: false);
            canBreak = AIBody.CanHitObject(server, player, out _, out noBreak);
            gatherOre = wanted.Count > 0;
            wantedFirst = gatherOre ? wanted[0] : ObjectID.None;
            gatherGoalItem = Goal.IsReal && Goal.kind == GoalKind.Gather ? Goal.item : ObjectID.None;
            nonExploreGoal = IsNonExploreGatherGoal(server, Goal);
            nonExploreVisible = false;
            S._wantedNow = new List<ObjectID>(wanted);
            blocks = new List<string>(guardBlocks);
            toolRed = 0;   // easiest tool-short goal wall in this build (visible walls and tunnel plans to goal ores; 0 = none)

            lCont = new List<AICandidate>(); lFollow = new List<AICandidate>();
            lMine = new List<AICandidate>(); lDig = new List<AICandidate>(); lRemember = new List<AICandidate>();
            lItem = new List<AICandidate>(); lDigExplore = new List<AICandidate>();
            lOther = new List<AICandidate>();
            lCombat = new List<AICandidate>();
        }

        internal bool Reachable(int2 t) => reach.Contains(t);
        internal bool StandReachable(int2 w) => StandReachableIn(reach, w);
        // 이동 문 고침 M1b (R1-3b): reached, or next to a tile reached, by the in-view flood that also passes the closed doors the walk may
        // pass (PassDoorTile) — the shared reach (ReachableInView, its walk lengths) is as it was; this one is made once per build on its first ask
        internal bool DoorReachable(int2 t) { if (doorReach == null) doorReach = ReachableInViewDoors(tr, o, me, objB); return AIDoorPass.ReachedOrBeside(doorReach, t.x, t.y); }
        internal bool DoorReachTile(int2 t) { if (doorReach == null) doorReach = ReachableInViewDoors(tr, o, me, objB); return doorReach.Contains((t.x, t.y)); }
        bool NeedsPick(AICandidate c) => c.kind == "mine" || c.kind == "root" || (c.kind == "dig" && (PlanC(server, player, c.tile, out _)?.walls.Count ?? 1) > 0);
        // 첫채집 (2026-11-27): a pick-hand break (sea shell, wingcover, feather) needs the root hand (a pick or a free hand), not a weapon
        bool BodyCan(AICandidate c) => c.kind == "continue" || ((canMine || !NeedsPick(c)) && (canFight || c.kind != "break" || c.pickHand)
            && (c.kind != "hoe_tile" || !c.toolShort)
            && (c.kind != "root" || canRoot) && (c.kind != "break" || (c.pickHand ? canRoot : canBreak)));
        bool Doable(AICandidate c) => c.kind == "continue" || BodyCan(c);
        int MinRed(int a, int b) => b <= 0 ? a : a <= 0 ? b : math.min(a, b);

        public void Continue()
        {
            var w = Window(server, player);
            if (w.B(AIWorldKeys.Common.SkillTravelWaitExit)) return;
            // a halted run (dead end, fork, loop, dark ahead): no "continue" either — it only kept the body standing
            // (2026-11-08 목표 계층 2단계, user: remove the no-effect choices; the restart / exit / other choices stay)
            if (w.B(AIWorldKeys.Common.SkillTravelHalted)) return;
            if (w.B(AIWorldKeys.Common.SkillOn))
            {
                string key = w.S(AIWorldKeys.Common.SkillKey);
                // progress: whether the running action was a goal step when it was chosen (a walk to a non-goal pickup is not)
                lCont.Add(new AICandidate { kind = "continue", key = key, run = w.I(AIWorldKeys.Common.SkillRun), progress = w.S(AIWorldKeys.Common.RunKey) != key || w.B(AIWorldKeys.Common.RunProgress) });
            }
        }

        public IEnumerable<int> AssembleSteps(Action<List<AICandidate>> complete)
        {
            if (!canMine)
                foreach (var l in new[] { lCont, lFollow, lCombat, lCraft, lLife, lMine, lDig, lRemember, lItem, lDigExplore, lOther, lDoor, lEdge })
                    if (l != null) foreach (var c in l.ToArray()) if (c.kind == "dig") foreach (var step in AheadPlan(c.tile)) yield return step;
            // Map each object once so list reordering and text changes refer back to the same row.
            var amap = new Dictionary<AICandidate, AsmCand>();
            var aback = new Dictionary<AsmCand, AICandidate>();
            AsmCand A(AICandidate c) { if (!amap.TryGetValue(c, out var x)) { HeadFields(c, out string hMode, out string hItem); x = new AsmCand { id = amap.Count + 1, kind = c.kind, key = c.key, mode = hMode, item = hItem, label = c.targetLabel ?? "", edgeRole = c.edgeRole, progress = c.progress, comesByItself = c.comesByItself, hasTile = c.hasTile, tx = c.tile.x, ty = c.tile.y, noSkip = AIWayMemory.IsGoalDesignated(Goal.kind, Goal.where, c.kind, c.key, c.progress, c.digOut, c.exploreDig, c.life != null && c.life.MatchesGoal, c.walkTarget) }; amap[c] = x; aback[x] = c; } return x; }
            List<AsmCand> As(List<AICandidate> l) => l.ConvertAll(A);
            void Back(List<AICandidate> l, List<AsmCand> al) { l.Clear(); foreach (var x in al) l.Add(aback[x]); }
            var ain = new AsmInput
            {
                goal = Goal.kind, free = false, closeFight = CloseFight(o) && !AICombatChoices.On, closeFightOff = false,
                curCombat = cur is KeepAwaySkill || cur is RetreatSkill || cur is EatSkill
                    || cur is TunnelSkill fts && !fts.IsFastWalk && fts.FillRetreat,
                curKey = curKey,
                lCont = As(lCont), lFollow = As(lFollow), lCombat = As(lCombat), lCraft = As(lCraft), lLife = As(lLife),
                lMine = As(lMine), lDig = As(lDig), lRemember = As(lRemember), lItem = As(lItem), lDigExplore = As(lDigExplore), lOther = As(lOther),
                lDoor = As(lDoor), lEdge = As(lEdge), breachCall = breachCall,
                foodPicks = new HashSet<AsmCand>(),
            };
            foreach (var c in foodPicks) ain.foodPicks.Add(A(c));
            List<AsmCand> alist; int noBody;
            using (AIFrameProf.S("cand.asm.select"))
                alist = AICandidateAssembler.Select(ain, c => Doable(aback[c]), c => BodyCan(aback[c]), out noBody);
            Back(lCont, ain.lCont); Back(lFollow, ain.lFollow); Back(lCombat, ain.lCombat); Back(lCraft, ain.lCraft); Back(lLife, ain.lLife);
            Back(lMine, ain.lMine); Back(lDig, ain.lDig); Back(lRemember, ain.lRemember); Back(lItem, ain.lItem); Back(lDigExplore, ain.lDigExplore); Back(lOther, ain.lOther);
            Back(lDoor, ain.lDoor); Back(lEdge, ain.lEdge);
            var list = alist.ConvertAll(x => aback[x]);
            if (noBody > 0)
            {
                if (!canMine) blocks.Add($"캐기·파기 {noBody}개 뺌: {noMine}");
                else if (!canFight) blocks.Add($"공격·부수기 뺌: {noFight}");
                if (canMine && !canRoot) blocks.Add($"뿌리 캐기 뺌(광선 무기는 벽만 캠): {noRoot}");
                if (canFight && !canBreak) blocks.Add($"부수기 뺌(광선 무기는 물체를 지나침): {noBreak}");
            }

            // Rows selected by the owning script are kept; the failure memory leaves out the others it skips.
            var beforeMark = new List<AsmCand>(alist);
            AICandidateAssembler.OfferTiles(alist, S._offerTiles);
            List<string> skipped; List<string> skippedKeys;   // the left-out lines and their keys (the edge facts below are found by the key)
            using (AIFrameProf.S("cand.asm.mark")) skipped = AIWayLayer.Choices.Mark(alist, StepScriptInCharge(), out skippedKeys);
            // 검수 Q2: a left-out dig / mine option whose way opens the base edge keeps that fact in the stall sentence of the
            // gather / craft goal ("되풀이 실패로 뺀 행동: …"), the same words as the options (P2)
            // 모드성능 S2: the dig plans of the left-out dig options whose edge fact is read below, measured ahead
            if (AIEdge.AnyPlanActive && skipped.Count > 0)
                foreach (var ac in beforeMark.ToArray())
                    if (!alist.Contains(ac) && ac.kind == "dig" && aback[ac].digEdgeOk == null && skippedKeys.IndexOf(ac.key) >= 0)
                        foreach (var step in AheadPlan(aback[ac].tile)) yield return step;
            if (AIEdge.AnyPlanActive && skipped.Count > 0)
                foreach (var ac in beforeMark)
                {
                    if (alist.Contains(ac) || (ac.kind != "dig" && ac.kind != "mine")) continue;
                    int si = skippedKeys.IndexOf(ac.key);
                    if (si < 0) continue;
                    try
                    {
                        var oc = aback[ac];
                        string fact = oc.kind == "dig" ? (oc.digEdgeOk == null ? AIPlaceGoal.EdgeText(PlanC(server, player, oc.tile, out _)).Trim() : "")
                            : AIBaseGuard.MineEdgeFact(AIEdge.WallFact(oc.tile));
                        skipped[si] = AIBaseGuard.WithEdgeFact(skipped[si], fact);
                    }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("brain: edge fact (left out) failed", e); }
                }
            Back(list, alist);
            S._skippedCandidates.Clear();
            S._skippedCandidates.AddRange(skipped);
            _skippedNote = skipped.Count == 0 ? "" : string.Join("; ", skipped);
            if (skipped.Count > 0) AIPlayerSpikeMod.Log($"BRAIN: left out by the failure memory: {_skippedNote}");
            // 검수 고칠 것 4: goal ways left out as dead ends keep their fact and their tool-short reduction (not only the build that planned them)
            toolRed = MinRed(toolRed, AIExpedition.ExcludedToolRed(query));
            { string xn = AIExpedition.ExcludedGoalNote(query); if (xn != "") blocks.Add(xn); }
            _toolShortRed = toolRed;
            S._hoeShort = hoeShort;
            _nonExploreGoal = nonExploreGoal;
            _nonExploreGoalRev = AIGoals.GoalRevision;
            _nonExploreVisible = nonExploreVisible;
            blocks.AddRange(AIPlaceSpot.TakeNoSpot(player));
            // the blocked targets
            SetBlockNote(blocks);
            if (AIInputTrim.LogChanged(ref S._blockLogged, _blockNote)) AIPlayerSpikeMod.Log($"BRAIN: blocked targets: {_blockNote}");

            var wait = new AICandidate { kind = "wait", key = "wait" };
            if (Goal.kind == GoalKind.Follow && _followHost.Known && _followHost.Near)
            {
                wait.entity = _followHost.Entity;
                wait.key = "wait:host:" + _followHost.Entity.Index;
                wait.targetLabel = _followHost.Label;
            }
            List<AsmCand> edgeCut;
            using (AIFrameProf.S("cand.asm.finish")) AICandidateAssembler.Finish(alist, A(wait), 0, out edgeCut);
            string edgeMoreNote = AICandidateAssembler.EdgeCutNote(edgeCut);   // recheck N4: the edge options left out, said in one line
            if (edgeMoreNote != "") AIPlayerSpikeMod.Log($"BRAIN: {edgeMoreNote}");
            Back(list, alist);
            foreach (var x in alist) aback[x].value = x.value;
            // a life execution whose explicit request is already confirmed is not offered again (the farm / maintenance scripts own theirs)
            if (!MaintenanceScriptInCharge && !FarmScriptInCharge)
                using (AIFrameProf.S("cand.asm.life")) list.RemoveAll(c => c.life != null && AILife.RequestSatisfied(c.life));
            // 탐험 지도 판정 2026-11-11: the dig choices of the map verdict (exploreDig) get no route plan in the build — the
            // verdict already says their way (walls the pick breaks, no edge wall, no explosive wall: JudgeDigs), and the dig
            // walk plans its real route when it starts. (A route plan per offered dig, on every exploration build, was the
            // build cost the parked first try was stopped for.)
            foreach (var candidate in list)
                if (candidate.kind == "dig" && candidate.exploreDig == 0 && !candidate.digBlind)
                    foreach (var step in PreparePlan(server, player, candidate.tile)) yield return step;
            // The cached plan is asked again here: PlanC sets AITunnel.LastToolShortRed / LastBlockKind / LastUnseenBlocked on a cache hit too.
            if (AIEdge.AnyPlanActive)
                foreach (var c in list)
                {
                    try
                    {
                        if (c.kind == "dig" && c.digEdgeOk == null && c.exploreDig == 0) PlanC(server, player, c.tile, out _);
                    }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("brain: edge fact failed", e); }
                    yield return 0;
                }
            // Review-5 G4: a chest area's representative walk whose prepared route is missing is not offered (the life tree
            // still lists every chest of that area; choosing one there prepares its own route).
            // 모드성능 S2: the representative walks' routes the filter below asks (the map-verdict digs were not prepared above), ahead
            foreach (var c in list.ToArray())
                if (c.kind == "dig" && AIInventory.IsAreaRepresentativeWalk(c.key)) foreach (var step in AheadPlan(c.tile)) yield return step;
            list.RemoveAll(c => c.kind == "dig" && AIInventory.IsAreaRepresentativeWalk(c.key) && PlanC(server, player, c.tile, out _) == null);
            foreach (var c in list)
                if (c.kind == "dig" && c.exploreDig == 0 && !c.digBlind)
                {
                    foreach (var step in EvaluateDigWallRiskSteps(c)) yield return step;
                    yield return 0;
                }
            if (Goal.kind == GoalKind.Gather && list.Exists(c => c.progress && (c.kind == "mine" || c.kind == "pickup"
                || c.kind == "dig" && c.exploreDig == 0 || c.kind == "gather_group"))) AIBoat.ClearBlock();
            AddCommonControls(list, Window(server, player));
            complete(list);
            yield return 0;
        }

        private IEnumerable<int> EvaluateDestWalkRiskSteps(List<AICandidate> list)
        {
            if (list == null) yield break;
            foreach (var c in list)
                if (c != null && c.kind == "dig" && c.progress && c.exploreDig == 0 && !c.digOut && !c.bossStand && !c.digBlind)
                    foreach (var step in EvaluateDigWallRiskSteps(c)) yield return step;
        }

        private IEnumerable<int> EvaluateDigWallRiskSteps(AICandidate c)
        {
            if (AheadPeek(c.tile, walkOnly: false, noExplosive: false, out var p0) && p0 != null && AIWallRisk.RouteText(p0, q => q.RiskText(server)) != "")
                foreach (var step in AheadPlan(c.tile, noExplosive: true)) yield return step;
            try
            {
                var plan = PlanC(server, player, c.tile, out _);
                string risk = AIWallRisk.RouteText(plan, p => p.RiskText(server));
                if (risk != "")
                {
                    var round = PlanC(server, player, c.tile, out _, noExplosive: true);
                    AIPlaceGoal.LogChangedBy($"avoidexp:{c.tile.x},{c.tile.y}", round != null ? $"ok {round.path.Count}/{round.walls.Count}" : "none",
                        $"TUNNEL avoid-explosive {(round == null ? "none" : AIDetonateRules.AvoidWayOk(round.path.Count, plan.path.Count) ? "ok" : "too-long")} target=({c.tile.x},{c.tile.y}){(round != null ? $" path {round.path.Count} walls {round.walls.Count} (the plain way {plan.path.Count} / {plan.walls.Count})" : "")}");
                    if (round != null && AIDetonateRules.AvoidWayOk(round.path.Count, plan.path.Count)) { c.digAvoidExplosive = true; risk = ""; }
                }
                c.digExplosive = risk != "";
                TunnelSkill.TripMemoryNote(server, c.tile);
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: wall risk failed", e); }
        }

        // Offers far keep-away when an agent's retreat policy raises FleeHpStart above the default 35% threshold.
        public void CombatAwayFarForPolicy()
        {
            var sp = AIPlanner.StepParamsFor(AIAgent.Cur?.Id);
            if (sp == null || sp.FleeHpStart <= 0.35f) return;
            if (o.enemies.Count == 0 || o.maxHealth <= 0 || o.health > o.maxHealth * sp.FleeHpStart) return;
            if (curKey == KeepAwaySkill.FarKey) return;
            for (int i = 0; i < lCombat.Count; i++)
            {
                string ck = lCombat[i].kind;
                if (ck == "retreat" || ck == "away") return;
            }
            SeenEnemy near = null;
            foreach (var x in o.enemies)
                if (x.dist <= sp.DangerEndTiles && !AIEdge.LastAssessedNoWay(x.entity) && !AIApproachRules.IsPassing(x.entity) && (near == null || x.dist < near.dist)) near = x;
            if (near == null) return;
            if (!KeepAwaySkill.PickTile(server, player, KeepAwaySkill.FarDist, out int2 to, out _, out _)) return;
            lCombat.Add(AIChoiceFactory.Make(new ChoiceFacts { Kind = "away", Key = KeepAwaySkill.FarKey, TileX = to.x, TileY = to.y }));
        }
    }
}
