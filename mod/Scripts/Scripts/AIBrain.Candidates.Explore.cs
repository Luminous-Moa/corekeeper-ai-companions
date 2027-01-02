// AIBrain candidate generator for layer-2 exploration digging (observed-map judge digs and frontier dig-out).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public float _frontierAt = -99f; public int2 _frontierTile;
        public List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> _frontier; public int _frontierExpanded;
        public AITunnel.FrontierBlockedCounts _frontierBlocked;
        public int _frontierNoNewGen = -1; public int _fJobNoNewGen = -1;
        public int _frontierFillSig, _fJobFillSig;
        public bool _fJobTrapped, _frontierTrapped, _blindAvoidTrapped, _frontierWalkComplete;
        public bool _frontierUnlimitedWalls, _fJobUnlimitedWalls;
        public AITunnel.FrontierJob _fJob; public float _fJobStarted; public int _fJobFrames; public bool _fPending;
        public bool _blindPending; public string _blindNote = "";
        public readonly List<(int x, int y, float until, int r, MoveBlindRules.BlindRejectKind kind)> _blindAvoid = new List<(int x, int y, float until, int r, MoveBlindRules.BlindRejectKind kind)>();
        public float _blindOpenSince = -1f; public bool _blindOpen; public int _blindRev = int.MinValue; public string _blindWorld;
        public bool _blindRound;
        public AICalcRecord _frontierCalc, _fJobCalc;
    }

    private sealed partial class CandBuild
    {
        private FillCaps _fillCaps;
        private bool _fillCapsRead;

        private FillCaps EnsureFillCaps()
        {
            if (_fillCapsRead) return _fillCaps;
            _fillCapsRead = true;
            var capsFor = AITunnel.PlanBatch.FillCapsFor;
            if (capsFor != null)
            {
                try { _fillCaps = capsFor(server, player, o.pos); }
                catch { _fillCaps = null; }
            }
            return _fillCaps;
        }

        // Layer-2b frontier dig-out pipeline: reuses a fresh background FrontierJob result or starts one, then plans up to DigOutPlanTries ends.
        private IEnumerable<int> DigOutSteps(string why, bool fromWatch = false)
        {
            if (why == null || !wantExplore || (cur is TunnelSkill ts && !ts.IsFastWalk) || !canMine) yield break;
            var st = S;
            bool digMode = AIBrain.IsDigExploreMode;
            int maxFills = AIBrain.BlindMaxFills(fromWatch);
            var fillCaps = EnsureFillCaps();
            int fillAvail = fillCaps?.Total ?? 0;
            int fillSig = MoveBlindRules.FillSig(fillCaps, maxFills, fillCaps?.BanHash ?? 0);
            bool hasJudgeDig = lDigExplore.Exists(c => c.exploreDig != 0);
            bool excludeWalk = fromWatch || JudgeWalk.New;
            bool suppressBlocks = MoveBlindRules.ShouldSuppressBlindBlocks(fromWatch, JudgeWalk.New, hasJudgeDig);
            bool trappedNow = false;
            Func<int2, ObjectID, bool> placedCloser = null;
            float age = 0f; int moved = 999; bool pending = false; bool frontierWalkComplete = false;
            List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> frontier = null;
            AITunnel.FrontierBlockedCounts frontierBlocked = default;
            List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> directEnds = null;
            List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> deepEnds = null;
            List<(int x, int y, int r)> avoid = null;
            using (AIFrameProf.S("cand.digout"))
            {
                float tf = Time.realtimeSinceStartup;
                int nonewGen = AITravel.NoNewGen;
                trappedNow = _building != null && _building.Trapped;
                if (!trappedNow) { try { placedCloser = AIWayLayer.PlacedWallCloser(server, player); } catch { } }
                if (st._fJob != null && MoveBlindRules.FrontierJobStale(st._fJobNoNewGen, nonewGen, st._fJobTrapped, trappedNow, st._fJobFillSig, fillSig, st._fJobUnlimitedWalls, digMode))
                {
                    string discardWhy = "";
                    if (st._fJobNoNewGen != nonewGen) discardWhy = "nonewGen";
                    if (st._fJobTrapped != trappedNow) discardWhy = discardWhy == "" ? "trapped" : discardWhy + "+trapped";
                    if (st._fJobFillSig != fillSig) discardWhy = discardWhy == "" ? "fillSig" : discardWhy + "+fillSig";
                    if (st._fJobUnlimitedWalls != digMode) discardWhy = discardWhy == "" ? "unlimitedWalls" : discardWhy + "+unlimitedWalls";
                    AIPlayerSpikeMod.Log($"BRAIN: frontier search discard reason={discardWhy} frames={st._fJobFrames} age={tf - st._fJobStarted:F1}s");
                    st._fJob.Dispose(); st._fJob = null; st._fJobCalc = null;
                }
                if (st._blindAvoidTrapped != trappedNow)
                { st._blindAvoid.Clear(); st._blindRound = false; st._blindOpenSince = -1f; st._blindAvoidTrapped = trappedNow; }
                bool have = MoveBlindRules.FrontierCacheValid(st._frontier != null, st._frontierNoNewGen, nonewGen, st._frontierTrapped, trappedNow, st._frontierFillSig, fillSig, st._frontierUnlimitedWalls, digMode);
                age = tf - st._frontierAt; moved = have ? math.cmax(math.abs(st._frontierTile - me)) : 999;
                if (!MoveBlindRules.FrontierCacheFresh(have, age, moved, JudgeWalk.New) && st._fJob == null)
                {
                    using (AIFrameProf.S("frontier.job.new"))
                        st._fJob = new AITunnel.FrontierJob(server, player, trappedNow ? null : placedCloser, trappedNow, maxFills, fillSig, existingFillCaps: fillCaps, unlimitedWalls: digMode);
                    st._fJobStarted = tf; st._fJobFrames = 0; st._fJobNoNewGen = nonewGen; st._fJobTrapped = trappedNow; st._fJobFillSig = fillSig; st._fJobUnlimitedWalls = digMode;
                    AIPlayerSpikeMod.Log($"BRAIN: frontier search start at=({me.x},{me.y}) trapped={trappedNow} maxFills={maxFills} fillSig={fillSig} openWalk={JudgeWalk.New} unlimitedWalls={digMode} reason={(have ? $"stale(age={age:F1}s,moved={moved})" : "none")}");
                    st._fJobCalc = AIWCalc.BeginExploreFrontier(tf, st._fJob.Start, me, trappedNow);
                }
                if (!MoveBlindRules.FrontierCacheUsable(have, age, moved, JudgeWalk.New))
                {
                    if (MoveBlindRules.ShouldSetFrontierPending(JudgeWalk.New, hasJudgeDig, digMode)) st._fPending = true;
                    st._blindPending = true;
                    pending = true;
                }
                else
                {
                    AILiveWorld.Active?.UseCalc(st._frontierCalc?.Id, age, moved, "explore.frontier");
                    frontier = st._frontier;
                    frontierBlocked = st._frontierBlocked;
                    frontierWalkComplete = st._frontierWalkComplete;
                    directEnds = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>();
                    deepEnds = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>();
                    foreach (var e in frontier)
                    {
                        if (e.deep) deepEnds.Add(e);
                        else if (!excludeWalk || !e.walkReachable) directEnds.Add(e);
                    }
                    avoid = BlindAvoid(frontier);
                }
            }
            if (pending) yield break;
            int added = 0, addedWallMass = 0, tier0Added = 0, staleSkipped = 0; float tnow = Time.realtimeSinceStartup; var tried = new List<(int x, int y, int r)>();
            foreach (var c in lDigExplore) if (c.exploreDig != 0) tried.Add((c.tile.x, c.tile.y, MoveBlindRules.ClusterTiles));
            bool ranOut = true;
            var rejects = new MoveBlindRules.BlindRejectCounts();
            for (int tier = 0; tier < 3; tier++)
            {
                if (tier == 1 && !MoveBlindRules.ShouldEnterDeepTier(digMode, added, addedWallMass, deepEnds.Count)) continue;
                bool fenceFallback = tier == 2;
                if (fenceFallback && (added > 0 || !ranOut || rejects.Fenced <= 0 || JudgeWalk.New || hasJudgeDig
                    || !AIBrain.BlindFenceFallbackWanted))
                    break;
                bool bonusOnly = !fenceFallback && MoveBlindRules.IsPureWallBonusTier(tier, digMode, tier0Added);
                List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> tierEnds;
                if (tier == 0) tierEnds = directEnds;
                else if (tier == 1) tierEnds = deepEnds;
                else
                {
                    tierEnds = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>(directEnds.Count + deepEnds.Count);
                    tierEnds.AddRange(directEnds);
                    tierEnds.AddRange(deepEnds);
                }
                if (tierEnds.Count == 0) continue;
                MoveBlindRules.Queue bq;
                using (AIFrameProf.S("cand.digout"))
                {
                    bq = AIBrain.MoveScriptBlindQueue(server, player, tierEnds.ConvertAll(e => (e.t.x, e.t.y, e.novelty, e.cost)), me, avoid, S._blindAvoid, fromWatch, ref rejects, fillAvail, digMode: digMode, followHost: _followHost, mePos: o.pos.xz, now: tnow, allowFenceFallback: fenceFallback);
                    if (!fenceFallback) rejects.Fenced += bq.Fenced;
                }
                int tries = 0; bool tierRanOut = false;
                for (int qn = 0; ; qn++)
                {
                    if (AITravel.TestOnlyNothingNew) yield break;
                    int qi = -1;
                    bool stopTier = false;
                    (int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable) f = default;
                    string k = "";
                    bool isWall = false, isRoot = false;
                    using (AIFrameProf.S("cand.digout"))
                    {
                        while (true)
                        {
                            qi = bq.Next();
                            if (qi < 0) { tierRanOut = true; stopTier = true; break; }
                            f = tierEnds[qi];
                            if (excludeWalk && f.walkReachable) continue;
                            if ((bonusOnly ? addedWallMass >= 1 : added >= AINoProgress.DigOutChoices) || tries >= AINoProgress.DigOutPlanTries) { stopTier = true; break; }
                            k = $"dig:{f.t.x},{f.t.y}";
                            if (k == curKey || lDigExplore.Exists(c => c.key == k) || DirectRoute(k)) continue;
                            if (BlindNearTried(f.t, tried)) continue;
                            if (AIWayLayer.Memory.SkipTile(f.t.x, f.t.y, true)) continue;
                            if (AIVision.CanSee(o.pos, f.t))
                            {
                                tr.Read(f.t, out var cell);
                                if (cell.HasWall && cell.HasImmune) continue;
                                isWall = cell.HasWall;
                                isRoot = cell.HasRoot;
                            }
                            else
                            {
                                byte mapWhy = AITravel.MapWhy(f.t);
                                if (mapWhy == AIMapWhy.ImmuneWall) continue;
                                isWall = mapWhy == AIMapWhy.Wall;
                                isRoot = mapWhy == AIMapWhy.Root;
                            }
                            bool isWallOrRoot = isWall || isRoot;
                            float distToEnd = math.distance(o.pos.xz, (float2)f.t);
                            if (MoveBlindRules.IsAlreadyArrivedEmptyEnd(isWallOrRoot, distToEnd, AIPlaces.TunnelArrive))
                            {
                                staleSkipped++;
                                continue;
                            }
                            if (!f.deep && !isWallOrRoot)
                            {
                                bool hasUnseen = !AITravel.Known(f.t) || AIInventory.HasUnseenCardinalNeighbor(server, player, f.t);
                                if (MoveBlindRules.IsStaleKnownFrontierEnd(f.deep, isWallOrRoot, hasUnseen))
                                {
                                    staleSkipped++;
                                    continue;
                                }
                            }
                            tries++; bq.Planned();
                            break;
                        }
                    }
                    if (stopTier) break;
                    foreach (var step in AheadPlan(f.t, noExplosive: true, allowEdge: trappedNow, closeWall: trappedNow ? null : placedCloser, strictEdge: !trappedNow, maxFills: maxFills)) yield return step;
                    TunnelPlan plan = null; string planWhy = ""; AITunnelSearch.PlanBlockKind blockKind = AITunnelSearch.PlanBlockKind.None;
                    using (AIFrameProf.S("cand.digout"))
                    {
                        AITunnel.LastBlockKind = AITunnelSearch.PlanBlockKind.None;
                        try { plan = AIBrain.MoveScriptBlindPlan(server, player, f.t, trappedNow, placedCloser, out planWhy, maxFills: maxFills); blockKind = AITunnel.LastBlockKind; } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: dig-out plan failed", e); }
                    }
                    yield return 0;
                    using (AIFrameProf.S("cand.digout"))
                    {
                        if (plan == null)
                        {
                            if (!suppressBlocks) blocks.Add($"{f.dir}쪽 안 본 땅 끝 ({f.t.x},{f.t.y}): {planWhy}");
                            else AIPlayerSpikeMod.Log($"BRAIN: dig-out skip ({f.t.x},{f.t.y}): {planWhy}");
                            var planReject = MoveBlindRules.FromPlanBlock(blockKind);
                            rejects.Add(planReject);
                            BlindRefused(f.t, tried, tnow, true, planReject);
                            continue;
                        }
                        if (MoveBlindRules.RejectZeroWalkEnd(excludeWalk, plan.walls.Count, plan.fills.Count, plan.partial, frontierWalkComplete))
                        {
                            if (!suppressBlocks) blocks.Add($"{f.dir}쪽 안 본 땅 끝 ({f.t.x},{f.t.y}): 부술 벽 0개(걸어서 닿는 끝)");
                            else AIPlayerSpikeMod.Log($"BRAIN: dig-out skip ({f.t.x},{f.t.y}): zero-wall walk-reachable");
                            rejects.Add(MoveBlindRules.BlindRejectKind.ZeroWalls);
                            tried.Add((f.t.x, f.t.y, MoveBlindRules.RefuseRadius(false)));
                            continue;
                        }
                        bool heap = false;
                        string no = AIBrain.MoveScriptBlindNo(plan, fromWatch, trappedNow, out heap, out var rejectKind, isWallEnd: isWall, digMode: digMode);
                        if (no != null)
                        {
                            if (!suppressBlocks) blocks.Add($"{f.dir}쪽 안 본 땅 파기 ({f.t.x},{f.t.y}): {no}");
                            else AIPlayerSpikeMod.Log($"BRAIN: dig-out skip ({f.t.x},{f.t.y}): {no}");
                            rejects.Add(rejectKind);
                            BlindRefused(f.t, tried, tnow, heap, rejectKind);
                            continue;
                        }
                        if (bonusOnly && (!isWall || plan.fills.Count > 0))
                            continue;
                        bool digWall = isWall || isRoot;
                        float secs = plan.ConfirmedSeconds;
                        TunnelSkill.TripMemoryNote(server, f.t);   // reading the member's trip record lets it go when its release condition is met
                        lDigExplore.Add(new AICandidate { kind = "dig", key = k, tile = f.t, digWall = digWall, digOut = true, targetLabel = $"{f.dir}쪽 기억한 탐색 끝", progress = Goal.kind == GoalKind.Explore,
                            exploreEstSeconds = secs, exploreHasFill = plan.fills.Count > 0, digMaxFills = maxFills });
                        AIBrain.MoveScriptBlindMark(lDigExplore[lDigExplore.Count - 1]);
                        AIBrain.MoveCommonTrappedMark(lDigExplore[lDigExplore.Count - 1]);
                        added++;
                        if (isWall && plan.fills.Count == 0) addedWallMass++;
                    }
                }
                ranOut &= tierRanOut;
                if (tier == 0) tier0Added = added;
            }
            using (AIFrameProf.S("cand.digout"))
            {
                if (added == 0 && ranOut && staleSkipped > 0 && rejects.ReportedTotal == 0 && rejects.NoPath == 0 && rejects.ZeroWalls == 0)
                {
                    st._frontier = null;
                    st._frontierAt = -99f;
                    if (MoveBlindRules.ShouldSetFrontierPending(JudgeWalk.New, hasJudgeDig, digMode)) st._fPending = true;
                    st._blindPending = true;
                    st._blindOpen = false;
                    st._blindNote = "";
                    AIPlayerSpikeMod.Log($"BRAIN: dig-out cache invalidated — {staleSkipped} stale/arrived empty ends skipped");
                }
                else
                {
                    MoveBlindRules.RoundAfter(ranOut, added, tnow, ref st._blindRound, ref st._blindOpenSince);
                    st._blindOpen = !st._blindRound;
                    if (added == 0)
                    {
                        if (JudgeWalk.New || lDigExplore.Count > 0)
                        {
                            st._blindNote = "";
                        }
                        else
                        {
                            int usableFrontier = directEnds.Count + deepEnds.Count;
                            if (usableFrontier == 0)
                            {
                                rejects.Explosive += frontierBlocked.Explosive;
                                rejects.BaseEdge += frontierBlocked.BaseEdge + frontierBlocked.Placed;
                                rejects.FillLimit += frontierBlocked.FillLimit;
                                rejects.FillShort += frontierBlocked.FillShort;
                                rejects.OutOfRange += frontierBlocked.RangeCap;
                            }
                            string note = MoveBlindRules.NoOfferNote(usableFrontier, ranOut, in rejects);
                            st._blindNote = note;
                            if (fromWatch && !string.IsNullOrEmpty(note)) blocks.Add(note);
                        }
                    }
                    if (added > 0) AIPlayerSpikeMod.Log($"BRAIN: dig-out choices {added} ({why}){(fromWatch ? " [watch]" : " [blind]")} trapped={trappedNow}; frontier result {age:F0}s old, moved {moved}");
                }
            }
        }

        private List<(int x, int y, int r)> BlindAvoid(List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> ends)
        {
            float tnow = Time.realtimeSinceStartup; var pts = new List<(int x, int y, int r)>(); var sb = S;
            if (MoveBlindRules.NewScope(AIGoals.GoalRevision, AIPlayerSpikeMod.WorldId, ref sb._blindRev, ref sb._blindWorld)) { sb._blindAvoid.Clear(); sb._blindRound = false; sb._blindOpenSince = -1f; }
            MoveBlindRules.ForgetRefused(S._blindAvoid, tnow, S._blindRound);
            foreach (var a in S._blindAvoid) pts.Add((a.x, a.y, a.r));
            foreach (var e in ends) if (AIWayLayer.Choices.BlindNear(e.t.x, e.t.y)) pts.Add((e.t.x, e.t.y, MoveBlindRules.RefuseRadius(true)));
            foreach (var bf in AIWayLayer.Memory.BlindFails()) pts.Add((bf.x, bf.y, MoveBlindRules.RefuseRadius(true)));
            return pts;
        }
        private static bool BlindNearTried(int2 t, List<(int x, int y, int r)> tried) => MoveBlindRules.Covered(t.x, t.y, tried);
        private void BlindRefused(int2 t, List<(int x, int y, int r)> tried, float tnow, bool heap, MoveBlindRules.BlindRejectKind kind) { int r = MoveBlindRules.RefuseRadius(heap); tried.Add((t.x, t.y, r)); S._blindAvoid.Add((t.x, t.y, tnow + MoveBlindRules.RefusedSeconds, r, kind)); }
        // Frontier blind-dig reason for this build when explore, destination, or gather exploration is active (coexists with open walk and observed-map digs); null when not wanted.
        private bool _judgedNow;
        private string BlindDigWhy()
        {
            if (!_judgedNow || !AIBrain.ExploreBlindWanted(lCraft, _judgedNow, server, player)) return null;
            if (JudgeWalk.New) return "열린 길 밖의 안 본 땅으로 뚫고 나아감";
            if (lDigExplore.Exists(c => c.exploreDig != 0)) return "가까운 파기 외에 더 먼 안 본 땅 끝으로 나아감";
            return "걸어서 갈 새 곳도, 지도 판정의 파는 길(본 땅까지 벽·메우기 4칸·30칸 안)도 없음";
        }
        public AIExploreJudge.ExitVerdict JudgeWalk;   // this build's whole-map verdict (new ground on foot from here; or none, and whether the walk left the judged window)
        private void JudgeDigs(bool wayOut)
        {
            if (!wantExplore || (cur is TunnelSkill ts && !ts.IsFastWalk) || !canMine) return;
            AITravel.ObserveView(server, player, AIBrain.JudgeViewMoved(me));
            var at = AITravel.Cell(me);
            AITravel.CaptureBoatMode(server, player);
            var look = AITravel.Judge(at);
            JudgeWalk = look.Walk; _judgedNow = true;
            var fillCaps = EnsureFillCaps();
            int dmg = est; var byTileset = new Dictionary<int, int>(); var byRoot = new Dictionary<int, int>();
            int rootDmg = canRoot ? AITunnel.PlannedDamage(server, player, out _, out _, wall: false) : 0;
            bool edgeRule = true;
            AIExploreJudge.DigStep WallStep(int2 t, int ts)
            {
                if (ts == AIMapWhy.UnknownTileset) return default;
                if (edgeRule && AIEdge.AnyPlanActive && AIEdge.OpensEdge(t)) return default;
                if (!byTileset.TryGetValue(ts, out int h))
                {
                    h = AIPathBreak.Hits(AIWallData.TryGet(server, ts, out int hp, out int red, out ObjectID wallObj), hp, red, dmg);
                    if (h > 0 && AIWallData.RiskText(server, wallObj) != "") h = 0;
                    byTileset[ts] = h;
                }
                return h > 0 ? new AIExploreJudge.DigStep(AIExploreJudge.DigStepKind.Wall, h) : default;
            }
            AIExploreJudge.DigStep RootStep(int ts)
            {
                if (rootDmg <= 0 || ts == AIMapWhy.UnknownTileset) return default;
                if (!byRoot.TryGetValue(ts, out int rh))
                { rh = AIPathBreak.Hits(AIWallData.TryGetTile(server, TileType.bigRoot, ts, out int rhp, out int rred, out _), rhp, rred, rootDmg); byRoot[ts] = rh; }
                return rh > 0 ? new AIExploreJudge.DigStep(AIExploreJudge.DigStepKind.Root, rh) : default;
            }
            int2? seaBlock = null;
            AIExploreJudge.DigStep FillStep(int2 t, FillKind fk)
            {
                if (!seaBlock.HasValue && Goal.kind == GoalKind.Explore && fk == FillKind.Water && fillCaps != null
                    && !fillCaps.HasBagBoat && !fillCaps.RidingBoat && !fillCaps.HasUnrecoveredInWindow
                    && fillCaps.InBase?.Invoke(t.x, t.y) != true && fillCaps.IsSeaWideWater?.Invoke(t.x, t.y) == true)
                    seaBlock = t;
                if (fillCaps == null || !AIFillCross.Fillable(fillCaps, fk, t.x, t.y)) return default;
                return new AIExploreJudge.DigStep(fk == FillKind.Water ? AIExploreJudge.DigStepKind.FillWater : fk == FillKind.Pit ? AIExploreJudge.DigStepKind.FillPit : AIExploreJudge.DigStepKind.FillLava);
            }
            Func<AITravelRules.Cell, AIExploreJudge.DigStep> stepOf = c =>
            {
                var t = AITravel.Tile(c);
                if (AIVision.CanSee(o.pos, t))
                {
                    tr.Read(t, out var cell);
                    if (cell.HasWall) return cell.HasImmune ? default : WallStep(t, cell.Wall.tileset);
                    if (cell.HasRoot) return RootStep(cell.Root.tileset);
                    if (!cell.Walkable) return FillStep(t, AIPlaceSpot.FillKindOf(cell));
                    return default;
                }
                if (!AITravel.TryGetObservedTile(t, out var obs)) return default;
                if (obs.Why == AIMapWhy.Wall) return WallStep(t, obs.Tileset);
                if (obs.Why == AIMapWhy.Root) return RootStep(obs.Tileset);
                if (!obs.WaterOverGround) return FillStep(t, AIMapWhy.FillKindFromWhy(obs.Why));
                return default;
            };
            int fillSig = MoveBlindRules.FillSig(fillCaps, AIExploreJudge.DigMaxWalls, fillCaps?.BanHash ?? 0);
            int digKey = unchecked((dmg * 4096 + rootDmg) * 397 ^ fillSig);
            digKey ^= fillCaps?.RemainingSeaFillBudget ?? 0;
            var digs = look.Digs(stepOf, fillCaps, digKey);
            bool trapped = false;
            TrappedVerdict trappedVerdict = default;
            if (AIEdge.AnyPlanActive && digs.Count == 0)
            {
                trappedVerdict = AIWayLayer.Trapped(server, player, look, protectOwnEdge: true, tr: tr, miningDamage: dmg);
                if (trappedVerdict.IsTrapped)
                {
                    trapped = true;
                    edgeRule = false;
                    var withoutDigs = look.Digs(stepOf, fillCaps, MoveStepRules.JudgeKeyTrapped(digKey));
                    if (withoutDigs.Count > 0)
                    {
                        digs = withoutDigs;
                        AIPlayerSpikeMod.Log($"BRAIN: explore-judge at ({me.x},{me.y}): no way out — dig ways past the base perimeter offered (trapped={AIWayRules.TrappedWord(trappedVerdict)}, {withoutDigs.Count})");
                    }
                }
            }
            AIBrain.MoveCommonJudgeTrapped(trapped, judged: true);
            (int x, int y)? toward = null;
            (int x, int y)? from = null;
            if (Goal.kind == GoalKind.Gather && AIBrain.GatherScriptInCharge)
            {
                toward = AIBrain.GatherExploreToward(lRemember, o.pos.xz, Time.realtimeSinceStartup);
            }
            else if (AIBrain.MoveScriptInCharge)
            {
                if (AIBrain.DestApproachOn && AIBrain.DestApproachDest(out int2 daDest, out _))
                {
                    toward = (daDest.x, daDest.y);
                    from = (me.x, me.y);
                }
                else if ((Goal.kind == GoalKind.Goto || Goal.kind == GoalKind.Home || Goal.kind == GoalKind.Grave || Goal.kind == GoalKind.Hunt)
                    && AIBrain.MoveDest(server, player, out int2 mdDest, out _))
                {
                    toward = (mdDest.x, mdDest.y);
                    from = (me.x, me.y);
                }
                else if (Goal.kind == GoalKind.Follow && _followHost.Known && !_followHost.Near)
                {
                    toward = ((int)math.round(_followHost.X), (int)math.round(_followHost.Y));
                    from = (me.x, me.y);
                }
            }
            var picked = AIExploreJudge.Pick(digs, wayOut, look.Walk.New, d =>
            {
                string k = AIExploreJudge.DigKey(d);
                if (k == curKey || lDigExplore.Exists(c => c.key == k) || DirectRoute(k)) return true;
                return AIWayLayer.Choices.SkipSource(k, d.Target.X, d.Target.Y, AIBrain.MoveScriptInCharge);
            }, toward, from);
            if (!look.Walk.New && picked.Count == 0 && seaBlock.HasValue) AIBoat.NoteBlock(seaBlock.Value);
            for (int pi = 0; pi < picked.Count; pi++)
            {
                var d = picked[pi];
                var ch = AIExploreJudge.ChoiceOf(d, at, wayOut, Goal.kind == GoalKind.Explore);
                lDigExplore.Add(new AICandidate { kind = "dig", key = ch.Key, tile = new int2(ch.X, ch.Y), digWall = false, digOut = ch.Front, digEdgeOk = new List<int2>(), digArrive = ch.Arrive,
                    exploreDig = ch.Mark, exploreEstSeconds = ch.EstSeconds, exploreHasFill = ch.HasFill, digMaxFills = AIExploreJudge.DigMaxWalls,
                    targetLabel = ch.Label, progress = ch.Progress });
                AIBrain.MoveCommonTrappedMark(lDigExplore[lDigExplore.Count - 1]);
            }
            string line = $"explore-judge at ({me.x},{me.y}): on foot {look.Reached} cells{(look.WalkComplete ? "" : "+")}, new ground on foot {(look.Walk.New ? look.Walk.Steps + " steps" : "none")}; dig choices {picked.Count}"
                + (picked.Count > 0 ? " [" + string.Join(" | ", picked.ConvertAll(d => $"{AIExploreJudge.DigKey(d)} walls {d.Walls} roots {d.Roots}{(d.TotalFills > 0 ? $" fills {d.TotalFills}" : "")} steps {d.Steps} {(d.New ? "new" : "known")}")) + "]" : "")
                + (trappedVerdict.Judged ? $"; trapped={AIWayRules.TrappedWord(trappedVerdict)}" : "") + (wayOut ? " (way out wanted)" : "");
            if (JudgeLogChanged(line)) AIPlayerSpikeMod.Log($"BRAIN: {line}; damage {dmg} / root {rootDmg}, look {AITravel.LastJudgeMs:F2} ms (#{AITravel.JudgeCount}), work {look.Work}");
        }

        public IEnumerable<int> ExploreSteps()
        {
            // Walking and digging routes are both available to the script with the same route facts.
            // A gather goal looks for new ground when nothing in view can move it forward now: no mine/root/break or dig
            // toward a goal item that is a goal step, not about to be left out (two failures) and doable by the body.
            // Counting such options made a goal stall with "탐험할 새 구역 없음" although exploring was never looked at
            // (2026-11-04 넷이 함께 플레이 2차 t=746.5: both big roots in view left out after "길 없음" twice; tool-short goal
            // walls in view did the same). Free time explores nearby (in-view walks and screen-edge digs, no far frontier).
            // Hunger-only food options (break a plant / dig to one, not the goal's) carry progress=false, so they do not
            // stand in for the goal here either (먹거리 자급 1).
            // Availability is independent of the current goal. Generic exploration is progress only for Explore.
            wantExplore = true;
            gfacts = new List<string>();
            if (gatherOre)
            {
                int mineN = lMine.FindAll(c => c.kind == "mine").Count, mineOk = lMine.FindAll(c => c.kind == "mine" && c.progress).Count;
                int objN = lMine.FindAll(c => c.kind != "mine" && c.progress).Count;   // goal objects only (not hunger-only food)
                gfacts.Add($"보이는 목표 품목 벽 {mineN}개(닿는 것{(mineN > mineOk ? $", 그중 도구 부족 {mineN - mineOk}개" : "")})");
                if (objN > 0) gfacts.Add($"부수거나 캘 물체·뿌리 {objN}개");
                gfacts.Add($"기억한 목표 광석 {AIMemory.CountOres(wantedFirst)}곳");
                if (!canMine) gfacts.Add($"캐기·파기 불가: {noMine}");
            }
            _exploreFrontierNote = "";
            yield return R2Split;
            // Exploration digging: observed-map judge digs and frontier dig-out candidates coexist so time-based comparison can pick the faster option.
            string digOutWhy = AIBrain.DigOutWanted ? "같은 선택을 되풀이하며 같은 곳을 맴도는 중" : null;
            if (digOutWhy != null)
            {
                try { if (AITravel.ClosedSpace(me, out int closedCells)) digOutWhy += "; " + AITravelRules.ClosedText(closedCells); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: closed-space check failed", e); }
            }
            // Observed-map judge digs (within wall/fill limit and step radius); frontier dig-out runs afterward to supply longer-range unseen ends alongside them.
            AIBrain.MoveCommonJudgeTrapped(false);
            if (AIBrain.MoveScriptInCharge)
            {
                foreach (var step in EvaluateDestWalkRiskSteps(lCraft)) yield return step;
                foreach (var step in EvaluateDestWalkRiskSteps(lFollow)) yield return step;
            }
            if (AIExploreJudge.DigsOffered(Goal.kind == GoalKind.Explore, digOutWhy != null))
            {
                try { using (AIFrameProf.S("cand.judge")) JudgeDigs(digOutWhy != null || AIBrain.MoveScriptWayOut); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore judge failed", e); }
            }
            // 채집 스크립트 2026-11-11: while the script runs a gather step and this build has no goal step (nothing to mine, pick
            // up or walk to for the goal), the same dig choices are built for it — the script takes them only after the walking
            // exits to new ground; the way out to known ground too once its self-recovery reached digging (GatherScriptWayOut)
            // 채집 손 규칙 (dev-04 분석 6): a remembered target is a goal step only while the hand rules have not put
            // it off — Q1 'no' takes them all out of the script's picks, which then explores; without the dig choices it walked
            // the same exits until the no-progress watch (h1: 13 picks in 13.6 s, R6d only after NOPROGRESS)
            else if (AIBrain.GatherScriptInCharge && !lMine.Exists(c => c.progress) && !lItem.Exists(c => c.progress) && !lDig.Exists(c => c.progress) && (!lRemember.Exists(c => c.progress) || AIBrain.GatherHandPutOff))
            {
                try { using (AIFrameProf.S("cand.judge")) JudgeDigs(AIBrain.GatherScriptWayOut); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore judge (gather script) failed", e); }
            }
            else if (AIBrain.GatherScriptInCharge && !lMine.Exists(c => c.progress) && !lItem.Exists(c => c.progress) && !lDig.Exists(c => c.progress) && AIBrain.GatherRememberedAllResting(lRemember, o.pos.xz, Time.realtimeSinceStartup))
            {
                try { using (AIFrameProf.S("cand.judge")) JudgeDigs(AIBrain.GatherScriptWayOut); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore judge (gather trip-rest) failed", e); }
            }
            // 이동탐험 커밋 5 (설계 2-0): a goto / home / grave step the move rules are in charge of, with no walk to the destination
            // in this build (or the rules want a way out) — the same dig choices, for digging toward the destination
            else if (AIBrain.MoveScriptDestDigs(lCraft, server, player))
            {
                try { using (AIFrameProf.S("cand.judge")) JudgeDigs(AIBrain.MoveScriptWayOut); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore judge (move rules) failed", e); }
            }
            else if (AIBrain.MoveScriptFollowDigs(server, player, Time.realtimeSinceStartup, _followHost, lFollow, lMine, lDig, lCraft, lOther, curKey, Doable))
            {
                try { using (AIFrameProf.S("cand.judge")) JudgeDigs(AIBrain.MoveScriptWayOut); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: explore judge (follow rules) failed", e); }
            }
            S._blindPending = false; S._blindNote = ""; S._blindOpen = false;
            // an exploration's far walk is not let go for a dig: the ends to dig to are not searched while it runs
            string digOutTargetWhy = cur is TunnelSkill walking && walking.IsFarWalk && Goal.kind == GoalKind.Explore && !AIBrain.DestApproachOn ? null : digOutWhy ?? BlindDigWhy();
            foreach (var step in DigOutSteps(digOutTargetWhy, digOutWhy != null)) yield return step;
            try { AIFarExplore.AddRow(server, player, lDigExplore, curKey); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: far exploration row failed", e); }
            yield return 0;
        }
    }
}
