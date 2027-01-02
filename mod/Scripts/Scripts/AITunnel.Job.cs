using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AITunnel
{
    // Target work consists of a tree query, route reconstruction and the same two-pass choice.
    // A closed tree query handles a protected target as a terminal edge; it never starts another search.
    private sealed class SharedPlanSearch
    {
        public readonly SharedTrees Trees;
        private readonly int2 target;
        private readonly bool allowEdge;
        private AITunnelSearch.SharedSearchJob firstTree, secondTree;
        private AITunnelSearch.SharedQueryJob first, second;
        private int phase;
        public bool IsCompleted => phase == 8;
        public int LastStepWork { get; private set; }
        public List<(int x, int y)> Result { get; private set; }
        public bool UsedEdge { get; private set; }
        public bool FirstCapped => first != null && first.Capped;
        public bool AllCapped { get; private set; }
        public int EdgeClosed => allowEdge || first == null ? 0 : first.EdgeClosed;
        public int Passes { get; private set; } = 1;
        public double Ms1 => (firstTree?.ElapsedMilliseconds ?? 0) + (first?.ElapsedMilliseconds ?? 0);
        public double Ms2 => (secondTree?.ElapsedMilliseconds ?? 0) + (second?.ElapsedMilliseconds ?? 0);
        public AITunnelSearch.SharedSearchJob FirstTree => firstTree;
        public AITunnelSearch.SharedSearchJob SecondTree => Passes == 2 ? secondTree : null;

        public SharedPlanSearch(SharedTrees trees, int2 target, bool allowEdge)
        {
            Trees = trees; this.target = target; this.allowEdge = allowEdge;
        }
        private void Finish(List<(int x, int y)> route) { Result = route; phase = 8; }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            while (!IsCompleted && LastStepWork < workBudget)
            {
                if (phase == 0 || phase == 4)
                {
                    if (phase == 0 && firstTree == null) firstTree = Trees.Tree(allowEdge);
                    if (phase == 4 && secondTree == null) secondTree = Trees.Tree(true);
                    var tree = phase == 0 ? firstTree : secondTree;
                    bool done = Trees.Step(tree, workBudget - LastStepWork);
                    LastStepWork += tree.LastStepWork;
                    if (!done) return false;
                    phase++;
                    continue;
                }
                if (phase == 2 || phase == 6)
                {
                    var query = phase == 2 ? first : second;
                    bool done = query.Step(workBudget - LastStepWork);
                    LastStepWork += query.LastStepWork;
                    if (!done) return false;
                    phase++;
                    continue;
                }
                LastStepWork++;
                switch (phase)
                {
                    case 1:
                        first = firstTree.CreateQuery((target.x, target.y), Trees.Hits);
                        phase = 2;
                        break;
                    case 3:
                        if (first.Result != null || EdgeClosed == 0)
                        {
                            AllCapped = first.Result == null && FirstCapped;
                            Finish(first.Result);
                        }
                        else { Passes = 2; phase = 4; }
                        break;
                    case 5:
                        second = secondTree.CreateQuery((target.x, target.y), Trees.Hits);
                        phase = 6;
                        break;
                    case 7:
                        UsedEdge = second.Result != null;
                        AllCapped = second.Result == null && second.Capped;
                        Finish(second.Result);
                        break;
                }
            }
            return IsCompleted;
        }
    }

    // Main-thread continuation. Standalone jobs validate their own batch before returning.
    // Shared jobs retain the captured position while the character keeps walking.
    public sealed class PlanJob
    {
        private readonly World server;
        private readonly int2 target;
        private readonly int damageOverride;
        private readonly bool allowEdge;
        private readonly PlanBatch batch;
        private readonly bool validateOnCompletion, useShared, walkOnly, noExplosive, noFill, strictEdge, material, ownsBatch;
        private readonly int maxFills;
        private readonly Func<int2, ObjectID, bool> closeWall;
        private readonly Func<int2, FillKind, bool> banFill;
        private readonly (int x, int y, int r)[] extraAvoidZones;
        private readonly Dictionary<ObjectID, bool> explosiveObj = new Dictionary<ObjectID, bool>();
        private readonly TunnelPlan plan = new TunnelPlan();
        // The tile sets of this job's own single search (NewSearch); null before it and after ReleaseSearch.
        private HashSet<int2> visited, toolShort, immuneWalls;
        private JobScratch scratch;
        private static readonly HashSet<int2> NoTiles = new HashSet<int2>();
        internal sealed class JobScratch
        {
            internal readonly HashSet<int2> Visited = new HashSet<int2>(), ToolShort = new HashSet<int2>(), ImmuneWalls = new HashSet<int2>();
            internal const int PoolMax = 8, KeepMaxTiles = 1 << 14;
            static readonly Stack<JobScratch> _pool = new Stack<JobScratch>();
            internal static int Pooled => _pool.Count;
            internal static JobScratch Take() => _pool.Count > 0 ? _pool.Pop() : new JobScratch();
            internal static void Give(JobScratch s)
            {
                if (s.Visited.Count > KeepMaxTiles || _pool.Count >= PoolMax || _pool.Contains(s)) return;
                s.Visited.Clear(); s.ToolShort.Clear(); s.ImmuneWalls.Clear();
                _pool.Push(s);
            }
            internal static void ClearPool() => _pool.Clear();
        }
        private readonly System.Diagnostics.Stopwatch searchTime = new System.Diagnostics.Stopwatch();
        private int unknown, toolShortN, immuneWallN, phase, fillIndex;
        private string reason = "", reasonShape = "", fillRisk = "";
        private bool batchReleased, finishedChanged, finishedValidationCompleted;
        private string finishedBatchReason = "";
        public bool Changed => batchReleased ? finishedChanged : batch.Changed;
        public bool ValidationCompleted => batchReleased ? finishedValidationCompleted : batch.ValidationCompleted;
        public int LastValidationWork { get; private set; }
        private AITunnelSearch.FindAvoidingEdgeJob search;
        private SharedPlanSearch sharedSearch;
        private AITunnelMerge.Query merged;
        private HashSet<int2> mergedVisited;
        private bool mergedFinished;
        private List<(int x, int y)> found;
        private bool allCapped, sawExplosive;
        private AIBoatSearch.WaterFillGuard waterGuard;
        private bool triedBoat;
        private AIBoatSearch.BoatFindJob boatJob;
        private int boatCost;
        private (int x, int y)? boatGate;
        private bool InWindow(int x, int y) => x >= batch.WinLo.x && x <= batch.WinHi.x && y >= batch.WinLo.y && y <= batch.WinHi.y;

        private bool CheckWater => batch.FillCaps != null && batch.HasNavWater && !walkOnly && !noFill && !plan.usesBoat
            && (batch.FillCaps.IsSeaWater != null || batch.FillCaps.HasBagBoat || batch.FillCaps.RidingBoat);
        private bool WaterFill(int x, int y) => batch.TryFact(new int2(x, y), out var f)
            && f.Break == PathBreak.Fill && f.Fill == FillKind.Water;

        private bool RetryWater()
        {
            if (!CheckWater) return false;
            if (waterGuard == null) waterGuard = new AIBoatSearch.WaterFillGuard();
            var verdict = waterGuard.Review(found, batch.FillCaps, WaterFill, out var fourth);
            if (verdict == AIBoatSearch.WaterFillGuard.Verdict.Accept) return false;
            if (waterGuard.SeaBlocked) AIPlayerSpikeMod.Log($"BOAT-SEA-FILL-BLOCK {fourth.x},{fourth.y}");
            found = null;
            if (verdict == AIBoatSearch.WaterFillGuard.Verdict.Blocked)
            {
                phase = BeginBoat() ? 14 : 8;
                return true;
            }
            ReleaseSearch();
            merged = null; sharedSearch = null; mergedVisited = null; mergedFinished = false;
            plan.sharedSearch = plan.partial = plan.frontRun = plan.gateFront = plan.noCloser = false;
            frontJob = null; shutEdge = null; fullRoute = null;
            unknown = 0;
            search = NewSearch();
            phase = 4;
            return true;
        }

        private bool BeginBoat()
        {
            var caps = batch.FillCaps;
            if (triedBoat || walkOnly || caps == null || !caps.RidingBoat && (!batch.HasNavWater || !caps.HasBagBoat && !caps.HasUnrecoveredInWindow)) return false;
            triedBoat = true;
            bool outside = caps.InBase?.Invoke(target.x, target.y) != true;
            PlanBatch.TileFact Tile(int x, int y) => batch.Fact(new int2(x, y));
            int Land(int x, int y)
            {
                if (!InWindow(x, y)) return -1;
                var t = new int2(x, y);
                var f = Tile(x, y);
                if (f.NavWater || f.Immune || f.Break == PathBreak.Fill || !allowEdge && batch.IsProtectedRoot(t, f)) return -1;
                if (f.Wall && (OpensEdgeAt(x, y) || closeWall?.Invoke(t, f.Object) == true || noExplosive && ExplosiveObj(f.Object))) return -1;
                int c = batch.CostOf(f, plan.damage);
                return c < 0 ? -1 : c + AvoidPenaltyAt(x, y);
            }
            var options = new AIBoatSearch.Options
            {
                HasBagBoat = caps.HasBagBoat, RidingBoat = caps.RidingBoat,
                Own = (x, y) => Tile(x, y).HasOwnBoatAt,
                Water = (x, y) => InWindow(x, y) && Tile(x, y).NavWater && AvoidPenaltyAt(x, y) == 0,
                CanLaunch = (x, y) => outside || caps.InBase?.Invoke(x, y) != true,
                Wall = (x, y) => Tile(x, y).Wall,
                CanLand = (x, y) => Tile(x, y).Wall || Tile(x, y).Walkable && !Tile(x, y).Solid
            };
            bool far = !InWindow(target.x, target.y);
            long best = AIWindowLeg.H((batch.Start.x, batch.Start.y), (target.x, target.y));
            bool Goal(int x, int y, bool riding)
            {
                if (!far) return x == target.x && y == target.y && boatJob.SailedTo(x, y);
                if (x != batch.WinLo.x && x != batch.WinHi.x && y != batch.WinLo.y && y != batch.WinHi.y) return false;
                if (!riding && !boatJob.SailedTo(x, y)) return false;
                long distance = AIWindowLeg.H((x, y), (target.x, target.y));
                if (distance < best) { boatGate = (x, y); best = distance; }
                return false;
            }
            boatJob = new AIBoatSearch.BoatFindJob((batch.Start.x, batch.Start.y), Goal, Land, options);
            return true;
        }

        private void FinishLandLeg()
        {
            if (plan.passes == 2) TwoPass++;
            if ((found == null || plan.ShutLeg || plan.noCloser || plan.nearFront) && BeginBoat())
            {
                phase = 14;
                return;
            }
            phase = found == null ? 8 : 6;
        }

        private bool LandingLeg()
        {
            if (found.Count == 0) return false;
            var t = new int2(found[0].x, found[0].y);
            var f = batch.Fact(t);
            if (!f.Wall && (!f.Walkable || f.Solid)) return false;
            plan.usesBoat = true;
            plan.pathOnBoat = new List<bool>(new bool[found.Count]);
            plan.shoreMineWalls = new List<int2>();
            if (f.Wall) plan.shoreMineWalls.Add(t);
            boatCost = (int)Math.Min(int.MaxValue, RouteCost(found) + AIBoatRules.DisembarkRecoverCost);
            return true;
        }

        private void ClassifySeaBlock()
        {
            var caps = batch.FillCaps;
            if (found != null && !plan.ShutLeg && !plan.noCloser || !batch.HasNavWater || walkOnly || caps?.IsSeaWideWater == null
                || allCapped || caps.HasBagBoat || caps.RidingBoat) return;
            bool wide = fs?.frontTally?.SeaWide == true;
            if (!wide && waterGuard?.SeaBlocked != true && (!plan.frontRun || plan.front.Settled == 0))
            {
                IEnumerable<int2> asked = sharedSearch != null ? sharedSearch.Trees.AskedTiles : (IEnumerable<int2>)Visited;
                foreach (var t in asked)
                {
                    if (!batch.TryFact(t, out var f) || !f.SeaWater || caps.InBase?.Invoke(t.x, t.y) == true
                        || caps.Banned?.Invoke(t.x, t.y) == true || !caps.IsSeaWideWater(t.x, t.y)) continue;
                    if (AIWindowLeg.H((t.x, t.y), (target.x, target.y)) >= AIWindowLeg.H((batch.Start.x, batch.Start.y), (target.x, target.y))) continue;
                    wide = true;
                    break;
                }
            }
            if (!wide && waterGuard?.SeaBlocked != true) return;
            var guard = waterGuard ?? new AIBoatSearch.WaterFillGuard();
            var kind = guard.Classify(wide, allCapped, strictEdge && plan.edgeClosed > 0,
                noExplosive && sawExplosive, ConfirmedToolShort, plan.frontRun ? plan.frontFacts.Immune > 0 : immuneWallN > 0,
                caps.HasBagBoat, caps.RidingBoat);
            if (kind != AITunnelSearch.PlanBlockKind.SeaNeedsBoat) return;
            BlockKind = kind;
            reason = reasonShape = AIFillCross.WhyNot(caps, FillKind.Water, false, seaWide: true);
            AIPlaceGoal.LogChangedBy($"boat:{target.x},{target.y}", reason, $"BOAT-SEA-FILL-BLOCK {target.x},{target.y}");
        }
        private double ms1, ms2;
        public bool IsCompleted { get; private set; }
        private bool jobReleased;
        private void ReleaseOwnedBatch()
        {
            if (!ownsBatch || batchReleased) return;
            batchReleased = true;
            finishedChanged = batch.Changed;
            finishedBatchReason = batch.Reason;
            finishedValidationCompleted = batch.ValidationCompleted;
            batch.Release();
        }
        // The single search's tables back to their pools, once: at the job's end, Abandon or the batch's Release, whichever comes first.
        internal void ReleaseSearch()
        {
            boatJob?.Release(); boatJob = null;
            var s = scratch; if (s == null) return;
            scratch = null;
            batch.SearchReturned(this);
            search.Release();
            if (PlanBatch.KeepVisited) return;
            visited = null; toolShort = null; immuneWalls = null;
            JobScratch.Give(s);
        }
        public void Abandon()
        {
            try
            {
                if (noFillJob != null) { try { noFillJob.Abandon(); } catch { } }
                if (!jobReleased) { jobReleased = true; batch.FinishJob(); }
            }
            finally
            {
                ReleaseSearch();
                ReleaseOwnedBatch();
            }
        }
        public int LastStepWork { get; private set; }
        private TunnelPlan result;
        public TunnelPlan Result { get => Changed ? null : result; private set => result = value; }
        public string Reason => Changed ? (batchReleased ? finishedBatchReason : batch.Reason) : reason;
        public string ReasonShape => Changed ? (batchReleased ? finishedBatchReason : batch.Reason) : (string.IsNullOrEmpty(reasonShape) ? reason : reasonShape);
        public bool AllCapped => !Changed && allCapped;
        public AITunnelSearch.PlanBlockKind BlockKind { get; private set; }
        public bool UnseenBlocked { get; private set; }
        public bool ConfirmedToolShort { get; private set; }
        public int ConfirmedToolShortRed { get; private set; }
        public int ImmuneWallCount => immuneWallN;
        public int PlannedDamageUsed => plan.damage;
        public (int x, int y)[] ConfirmedToolShortTiles { get; private set; }

        public PlanJob(World server, Entity player, int2 target, int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null, AILegHint legHint = null, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1, (int x, int y, int r)[] extraAvoidZones = null)
            : this(new PlanBatch(server, player, null, true), target, damageOverride, allowEdge, true, false, walkOnly, noExplosive, closeWall, legHint, false, banFill, strictEdge, maxFills, extraAvoidZones: extraAvoidZones) { }

        private readonly AILegHint legHint;
        internal long PathCost { get; private set; } = -1;
        public PlanBatch Batch => batch;

        internal PlanJob(PlanBatch batch, int2 target, int damageOverride, bool allowEdge, bool validateOnCompletion, bool useShared, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null, AILegHint legHint = null, bool noFill = false, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1, bool material = false, bool ownsBatch = false, (int x, int y, int r)[] extraAvoidZones = null)
        {
            this.legHint = legHint;
            this.material = material;
            this.ownsBatch = ownsBatch;
            if (noExplosive) useShared = false;
            if (closeWall != null) useShared = false;
            if (banFill != null) useShared = false;
            if (noFill) useShared = false;
            if (strictEdge) useShared = false;
            if (maxFills >= 0) useShared = false;
            if (extraAvoidZones != null && extraAvoidZones.Length > 0) useShared = false;
            this.extraAvoidZones = extraAvoidZones;
            this.maxFills = maxFills;
            this.noFill = noFill;
            this.strictEdge = strictEdge && !allowEdge;
            this.closeWall = closeWall;
            this.banFill = banFill;
            this.noExplosive = noExplosive;
            this.batch = batch; server = batch.server; this.target = target;
            if (walkOnly) { allowEdge = true; useShared = false; }
            this.damageOverride = damageOverride; this.allowEdge = allowEdge;
            this.validateOnCompletion = validateOnCompletion; this.useShared = useShared; this.walkOnly = walkOnly;
            plan.walkOnly = walkOnly; plan.noExplosive = noExplosive; plan.noFill = noFill;
            batch.RegisterJob(allowEdge);
        }

        public void RunUntilDone()
        {
            while (!Step(4096)) { }
        }

        // One unit is one initialization/finalization operation, one core search work unit, or one route tile.
        // Capturing the batch object scope is one indivisible query; work units do not imply a millisecond cap.
        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || batchReleased || workBudget <= 0) return IsCompleted;
            while (!IsCompleted && LastStepWork < workBudget)
            {
                if (phase == 14)
                {
                    batch.BeginReadStep();
                    int units = workBudget - LastStepWork;
                    bool done = boatJob.Step(units);
                    LastStepWork += units;
                    if (!done) return false;
                    var route = boatJob.Result;
                    if (route == null && !boatJob.Capped && boatGate.HasValue)
                    {
                        var gate = boatGate.Value;
                        route = boatJob.Route(gate.x, gate.y);
                        plan.partial = true;
                        plan.gate = new int2(gate.x, gate.y);
                        plan.estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(gate, (target.x, target.y)));
                        plan.FrontAtEdge = true;
                    }
                    allCapped |= boatJob.Capped;
                    boatJob.Release(); boatJob = null;
                    if (route == null)
                    {
                        phase = batch.FillCaps.RidingBoat ? 3 : found == null ? 8 : 6;
                        continue;
                    }
                    plan.partial = boatGate.HasValue;
                    plan.gateFront = plan.frontRun = plan.nearFront = plan.noCloser = plan.oldAway = plan.windowCut = false;
                    plan.front = default; plan.frontFacts = default;
                    plan.frontWords = plan.frontWordsShape = "";
                    shutEdge = null;
                    found = route.path;
                    plan.usesBoat = true;
                    plan.pathOnBoat = route.pathOnBoat;
                    plan.shoreMineWalls = route.shoreMineWalls.ConvertAll(t => new int2(t.x, t.y));
                    boatCost = route.Cost;
                    phase = 6;
                    continue;
                }
                if (phase == 4)
                {
                    batch.BeginReadStep();
                    searchTime.Start();
                    bool done;
                    try
                    {
                        if (sharedSearch != null)
                        {
                            done = sharedSearch.Step(workBudget - LastStepWork);
                            LastStepWork += sharedSearch.LastStepWork;
                        }
                        else if (merged != null)
                        {
                            done = merged.Step(workBudget - LastStepWork);
                            LastStepWork += merged.LastStepWork;
                            if (done && merged.NeedsFallback)
                            {
                                // the target is a closed edge wall of pass 1 (the separate search enters it, the shared
                                // expansion does not): the separate search, as before
                                merged = null; batch.MergeFallbacks++;
                                search = NewSearch();
                                done = false;
                            }
                        }
                        else
                        {
                            done = search.Step(workBudget - LastStepWork);
                            LastStepWork += search.LastStepWork;
                        }
                    }
                    finally { searchTime.Stop(); }
                    if (!done) return false;
                    phase = 5;
                    continue;
                }
                if (phase == 11)
                {
                    // farleg: the front gate's scan of the window (AIWindowLeg.FrontJob: ScanTiles tiles or one route a unit)
                    bool scanned = frontJob.Step(workBudget - LastStepWork);
                    LastStepWork += frontJob.LastStepWork;
                    if (!scanned) return false;
                    if (!FrontDone()) continue;   // pass 2's scan begun
                    FinishLandLeg();
                    continue;
                }
                if (phase == 12)
                {
                    // crossfill X4 (3-3, M8): the plan with the fill tiles closed, run here at the job's end (PlanC and the walk get one result)
                    bool closedDone;
                    try { closedDone = noFillJob.Step(workBudget - LastStepWork); }
                    catch { try { noFillJob.Abandon(); } catch { } throw; }
                    LastStepWork += noFillJob.LastStepWork;
                    if (!closedDone) return false;
                    phase = 8;
                    continue;
                }
                if (phase == 9)
                {
                    bool validated = StepValidation(Math.Min(32, workBudget - LastStepWork));
                    LastStepWork += LastValidationWork;
                    if (!validated) return false;
                    if (Changed) { Result = null; BlockKind = AITunnelSearch.PlanBlockKind.None; UnseenBlocked = false; ReleaseSearch(); ReleaseOwnedBatch(); IsCompleted = true; return true; }
                    phase = 10;
                    continue;
                }
                if (phase == 0 && !batch.Ready)
                {
                    batch.StepCapture(workBudget - LastStepWork);
                    LastStepWork += batch.LastStepWork;
                    if (!batch.Ready || LastStepWork >= workBudget) return false;
                }
                LastStepWork++;
                switch (phase)
                {
                    case 0:
                        Calls++;
                        plan.damage = batch.Damage; plan.miningEffect = batch.MiningEffect; plan.damageNote = batch.DamageNote;
                        if (damageOverride > 0) { plan.damage = damageOverride; plan.damageNote = $"시험용 가정 피해 {damageOverride}"; }
                        phase = 3;
                        break;
                    case 3:
                        if (batch.FillCaps?.RidingBoat == true && BeginBoat()) { phase = 14; break; }
                        if (!useShared && (!validateOnCompletion || material) && !PlanBatch.MergeOff && closeWall == null && banFill == null && !strictEdge && maxFills < 0 && (extraAvoidZones == null || extraAvoidZones.Length == 0) && (legHint == null || double.IsNaN(legHint.Best)))
                        {
                            var g = batch.MergeGroupFor(plan.damage, walkOnly, noExplosive, noFill, allowEdge);
                            bool closedPass = !allowEdge;
                            merged = new AITunnelMerge.Query(first => g.Get(first && closedPass), (target.x, target.y), closedPass);
                            batch.MergeRequests++;
                        }
                        else if (!useShared) search = NewSearch();
                        else sharedSearch = new SharedPlanSearch(batch.Trees(plan.damage, allowEdge), target, allowEdge);
                        phase = 4;
                        break;
                    case 5:
                        ReadSearchResult();
                        if (found == null && batch.WindowRadius > 0 && WindowLeg()) { phase = 11; break; }   // 모드성능 S4: a far target's first leg (one unit: ≤ 4·2R edge reads + the leg's parents); farleg: the front scan stepped (phase 11)
                        if (found != null && batch.WindowRadius > 0 && CheckFullRouteDrift()) { phase = 11; break; }
                        FinishLandLeg();
                        break;
                    case 6:
                        if (fillIndex == 0 && RetryWater()) break;
                        if (fillIndex == 0 && !walkOnly && !plan.usesBoat && batch.FillCaps?.RidingBoat == true && !LandingLeg())
                        { found = null; phase = 8; break; }
                        if (FillNext(plan, found)) break;
                        plan.SetRiskText(server, fillRisk);
                        foreach (var b in plan.breaks.Values) if (b.kind == PathBreak.Object) { plan.damageNote += "; " + batch.BreakNote; break; }   // 검수 작은 것 7
                        if (batch.RootNote != batch.DamageNote) foreach (var b in plan.breaks.Values) if (b.kind == PathBreak.RootTile) { plan.damageNote += $"; 뿌리는 {batch.RootNote}(피해 {batch.RootDamage}, 광선 무기는 벽만)"; break; }   // 실기결함 1
                        if (batch.FillCaps != null && plan.fills.Count > 0) plan.fillBag = batch.FillCaps.Total;   // crossfill X4: the bag's fill items said with the plan (재검수 N1: only a plan that fills — no side object else)
                        if (!noFill && FillShort()) { phase = 12; break; }   // crossfill X4 (3-3): more fill tiles than the bag's items — the plan with them closed
                        if (shutEdge != null && CheckWater && AIBoatSearch.WaterFillGuard.Violates(shutEdge, batch.FillCaps, WaterFill, out _)) shutEdge = null;
                        if (shutEdge != null && plan.edgeLeg == null)   // crossfill2 검수5 I1: a pocket's leg — its old edge leg
                        {
                            var og = oldGate;
                            plan.edgeLeg = new TunnelPlan { damage = plan.damage, miningEffect = plan.miningEffect, damageNote = plan.damageNote, walkOnly = plan.walkOnly, noExplosive = plan.noExplosive, noFill = plan.noFill, sharedSearch = plan.sharedSearch,
                                partial = true, gate = new int2(og.Tile.x, og.Tile.y), estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(og.Tile, (target.x, target.y))), edgeRoute = oldSecond, legTurned = og.Turned, legTaboo = og.Tabooed,
                                gateScore = og.Score, planDrift = shutEdgeDrift, frontRun = true, front = plan.front, frontFacts = plan.frontFacts, frontWords = plan.frontWords, startH = plan.startH, shutEdge = true };
                            fillIndex = 0; fillRisk = ""; phase = 13;
                            break;
                        }
                        phase = 8;
                        break;
                    case 13:
                        {
                            // crossfill2 검수5 I1: the old edge leg's tiles, walls and fill tiles (one tile a unit, as the plan's); too few blocks for its
                            // fill tiles: no old edge leg (the pocket's leg stays)
                            var el = plan.edgeLeg;
                            if (FillNext(el, shutEdge)) break;
                            el.SetRiskText(server, fillRisk);
                            if (batch.FillCaps != null && el.fills.Count > 0)
                            {
                                if (AIFillCross.Enough(batch.FillCaps.Items, el.FillsOf(FillKind.Water), el.FillsOf(FillKind.Pit), el.FillsOf(FillKind.Lava), out _)) el.fillBag = batch.FillCaps.Total;
                                else plan.edgeLeg = null;
                            }
                            phase = 8;   // (a pocket's leg has no edge detour: FrontDone set detour null)
                            break;
                        }
                    case 8:
                        batch.FinishJob(); jobReleased = true;
                        if (validateOnCompletion) { BeginValidation(); phase = 9; }
                        else phase = 10;
                        break;
                    case 10:
                        FinishSearch();
                        ClassifySeaBlock();
                        if (found == null && plan.windowCut) reason += WindowCutWords(batch.WindowRadius);   // 모드성능 S4
                        if (found != null) PathCost = plan.usesBoat ? boatCost : RouteCost(found);
                        LastToolShortRed = plan.toolShortRed;
                        LastBlockKind = BlockKind;
                        Result = found == null ? null : plan;
                        if (noFillJob != null) FillShortResult();
                        ReleaseSearch();
                        ReleaseOwnedBatch();
                        IsCompleted = true;
                        break;
                }
            }
            return IsCompleted;
        }

        private int Hits(PlanBatch.TileFact f) => batch.HitsOf(f, plan.damage);

        private AITunnelSearch.FindAvoidingEdgeJob NewSearch()
        {
            var s = batch.Pooled ? JobScratch.Take() : new JobScratch();
            visited = s.Visited; toolShort = s.ToolShort; immuneWalls = s.ImmuneWalls;
            if (batch.Pooled) { scratch = s; batch.SearchTaken(this); }
            return new AITunnelSearch.FindAvoidingEdgeJob((batch.Start.x, batch.Start.y), (target.x, target.y),
                batch.WinLo, batch.WinHi,
                (x, y) => Cost(new int2(x, y)), OpensEdgeAt, strictEdge: strictEdge, pooled: batch.Pooled);
        }

        // ---- 모드성능 S4 (설계 2-A, AIWindowLeg): the window's first leg
        public static string WindowCutWords(int r) => $"; 판단 창(반경 {r}칸) 안에서 본 것이며 창 밖으로 돌아오는 길은 계산하지 않음";
        // the passes of the finished search (its distances and parents); d2 null when pass 2 did not run
        private void SearchPasses(out AIWindowLeg.Dist d1, out Func<(int x, int y), (int x, int y)> p1, out AIWindowLeg.Dist d2, out Func<(int x, int y), (int x, int y)> p2, bool allowSucceeded = false)
        {
            d1 = null; p1 = null; d2 = null; p2 = null;
            if (sharedSearch != null)
            {
                var a = sharedSearch.FirstTree; var b = sharedSearch.SecondTree;
                if (a != null) { d1 = a.TryDistance; p1 = a.ParentOf; }
                if (b != null) { d2 = b.TryDistance; p2 = b.ParentOf; }
            }
            else if (merged != null)
            {
                var a = merged.Pass1; var b = merged.Pass2;
                if (a != null) { d1 = a.TryDistance; p1 = a.Parent; }
                if (b != null) { d2 = b.TryDistance; p2 = b.Parent; }
            }
            else if (search != null)
            {
                var a = search.FirstSearch; var b = search.SecondSearch;
                if (a != null) { d1 = allowSucceeded ? (AIWindowLeg.Dist)a.TrySettledDistance : a.TryDistance; p1 = a.ParentOf; }
                if (b != null) { d2 = allowSucceeded ? (AIWindowLeg.Dist)b.TrySettledDistance : b.TryDistance; p2 = b.ParentOf; }
            }
        }
        // No route in the window: a target outside it gets the leg to the best gate of pass 1 (the edge kept closed: pol.edge-door-first),
        // else of pass 2 (the edge open: edgeRoute); a target inside it is only marked when the search reached the window's edge.
        // farleg: true when a front scan was begun (phase 11 steps it; FrontDone ends it)
        private bool WindowLeg(bool allowSucceeded = false, bool wantUnseen = false)
        {
            SearchPasses(out var d1, out var p1, out var d2, out var p2, allowSucceeded);
            if (d1 == null) return false;
            var start = (batch.Start.x, batch.Start.y); var t = (target.x, target.y);
            bool inside = AIWindowLeg.Inside(start, batch.WindowRadius, t);
            var g = AIWindowLeg.Pick(start, batch.WinLo, batch.WinHi, t, d1, inside ? null : legHint);
            bool second = false;
            if (!g.Found && d2 != null) { g = AIWindowLeg.Pick(start, batch.WinLo, batch.WinHi, t, d2, inside ? null : legHint); second = true; }
            oldGate = g; oldSecond = second; oldInside = inside; fp1 = p1; fd2 = d2; fp2 = p2;
            // farleg F1: every target with no way in the window — the front gate decides (D1·D3·D5)
            frontSecond = false;
            if (fs != null && fs.frontTally != null) fs.frontTally.Reset();
            frontJob = new AIWindowLeg.FrontJob(start, batch.WinLo, batch.WinHi, t, d1, p1, legHint, ClassifyFn, wantUnseen: wantUnseen);
            return true;
        }
        // Active-trip full-route drift check: if an in-window route drifts past DriftTiles, run FrontJob to check for fog ahead.
        private bool CheckFullRouteDrift()
        {
            if (legHint == null || double.IsNaN(legHint.Best)) return false;
            var start = (batch.Start.x, batch.Start.y);
            var t = (target.x, target.y);
            double best = Math.Min(legHint.Best, AITrip.Dist(start, t));
            if (AIWindowLeg.RouteDrift(found, t, best) <= AIWindowLeg.DriftTiles) return false;
            if (!WindowLeg(allowSucceeded: true, wantUnseen: true)) return false;
            if (plan.edgeRoute && fd2 != null)
            {
                frontSecond = true;
                if (fs != null && fs.frontTally != null) fs.frontTally.Reset();
                frontJob = new AIWindowLeg.FrontJob(start, batch.WinLo, batch.WinHi, t, fd2, fp2, legHint, ClassifyFn, wantUnseen: true);
            }
            fullRoute = found;
            return true;
        }
        // crossfill X4 (3-3, M8): the route's fill tiles more than the bag's items (AIFillCross.Enough) — the plan with them closed (noFill: its own
        // search) runs once more at this job's end; its way is the result with the fact (fillNote), or none with the fact in the reason
        // (검수 S10: in one object made only when used)
        private sealed class FillSide
        {
            public PlanJob job;
            public (int w, int p, int l, int need, int bag) shortc;
            public bool overCap;
            public AIFillCross.FrontFillTally frontTally;
        }
        private FillSide fs;
        private PlanJob noFillJob { get => fs?.job; set => (fs ?? (fs = new FillSide())).job = value; }
        private (int w, int p, int l, int need, int bag) fillShort { get => fs?.shortc ?? default; set => (fs ?? (fs = new FillSide())).shortc = value; }
        private bool fillOverCap { get => fs != null && fs.overCap; set => (fs ?? (fs = new FillSide())).overCap = value; }
        private bool FillShort()
        {
            var caps = batch.FillCaps;
            if (caps == null || plan.fills.Count == 0) return false;
            int w = plan.FillsOf(FillKind.Water), p = plan.FillsOf(FillKind.Pit), l = plan.FillsOf(FillKind.Lava);
            int need = w + p + l;
            bool overCap = maxFills >= 0 && need > maxFills;
            bool enough = AIFillCross.Enough(caps.Items, w, p, l, out int have);
            if (!overCap && enough) return false;
            fillShort = (w, p, l, need, have);
            fillOverCap = overCap;
            noFillJob = new PlanJob(batch, target, damageOverride, allowEdge, false, false, walkOnly, noExplosive, closeWall, legHint, true, banFill, strictEdge, extraAvoidZones: extraAvoidZones);
            return true;
        }
        private void FillShortResult()
        {
            var (w, p, l, need, have) = fillShort;
            var r = noFillJob.Result;
            if (r != null)
            {
                r.fillNote = fillOverCap
                    ? $" {AIFillCross.KindsText(w, p, l)} 메우기 한도({maxFills}칸)를 넘어 메우지 않는 길로 우회."
                    : " " + AIFillCross.RoundWords(w, p, l, r.path.Count - plan.path.Count, need, have) + ".";
                r.fillBag = plan.fillBag; Result = r; PathCost = noFillJob.PathCost;
            }
            else if (fillOverCap)
            {
                Result = null;
                BlockKind = AITunnelSearch.PlanBlockKind.FillLimit;
                UnseenBlocked = false;
                LastBlockKind = BlockKind;
                reason = $"{noFillJob.Reason}; 메울 칸 {need}개(한도 {maxFills}칸)";
                reasonShape = $"{noFillJob.ReasonShape}; 메울 칸 #개(한도 #칸)";
            }
            else
            {
                Result = null;
                BlockKind = noFillJob.BlockKind;
                UnseenBlocked = noFillJob.UnseenBlocked;
                LastBlockKind = BlockKind;
                reason = noFillJob.Reason + "; " + AIFillCross.ShortWords(w, p, l, need, have);
                reasonShape = noFillJob.ReasonShape + "; " + AIFillCross.ShortWordsShape(w, p, l);
            }
        }
        // Counts target-side unfilled water, pit, lava, and over-ground tiles once per coordinate during FrontClassify.
        private bool IsFrontToward(int x, int y)
            => frontJob != null && AITrip.Dist((x, y), (target.x, target.y)) < frontJob.StartH;

        private void NoteFillWhy(int x, int y, FillKind k, bool waterOverGround)
        {
            if (!waterOverGround && (batch.FillCaps == null || k == FillKind.None)) return;
            var side = fs ?? (fs = new FillSide());
            var tally = side.frontTally ?? (side.frontTally = new AIFillCross.FrontFillTally());
            tally.Note(x, y, k, waterOverGround, IsFrontToward(x, y), batch.FillCaps);
        }
        private AIWindowLeg.Gate oldGate; private bool oldSecond, oldInside, frontSecond;
        private List<(int x, int y)> fullRoute;
        private List<(int x, int y)> shutEdge; private double shutEdgeDrift;   // crossfill2 검수5 I1: a pocket's leg's old edge route (null: none)
        private Func<(int x, int y), (int x, int y)> fp1, fp2; private AIWindowLeg.Dist fd2;
        private AIWindowLeg.FrontJob frontJob;
        private ObjectID frontToolShortExample = ObjectID.None;
        private int frontToolShortRed;
        private List<(int x, int y)> frontToolShortTiles;
        private AIWindowLeg.Classify _classifyFn; private AIWindowLeg.Classify ClassifyFn => _classifyFn ?? (_classifyFn = FrontClassify);   // 검수 M3: one delegate a job
        // the old edge gate: a far target with no front gate (FrontDone)
        private void OldLeg()
        {
            var g = oldGate; bool second = oldSecond;
            var start = (batch.Start.x, batch.Start.y); var t = (target.x, target.y);
            if (oldInside) { if (g.Found) { plan.windowCut = true; batch.WindowCuts++; } return; }
            if (!g.Found) return;   // the start's area lies inside the window: no way out of it at all (the reason as before)
            var route = AIWindowLeg.Route(start, g.Tile, second ? fp2 : fp1);
            if (route == null || route.Count == 0) return;
            found = route;
            plan.partial = true; plan.gate = new int2(g.Tile.x, g.Tile.y);
            plan.estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(g.Tile, t));
            plan.edgeRoute = second; plan.legTurned = g.Turned; plan.legTaboo = g.Tabooed;
            plan.gateScore = g.Score;
            batch.FarPlans++;
        }
        // the front scan done: pass 2's scan when pass 1 has no front gate (pol.edge-door-first, as the old gate; false: begun), then
        // its facts kept on the plan; the front gate is the leg, else the old gate's leg with the facts
        private bool FrontDone()
        {
            var fj = frontJob;
            if (fullRoute == null && !fj.Result.Found && !frontSecond && fd2 != null)
            {
                frontSecond = true; frontToolShortExample = ObjectID.None; frontToolShortRed = 0; frontToolShortTiles?.Clear();
                if (fs != null && fs.frontTally != null) fs.frontTally.Reset();
                frontJob = new AIWindowLeg.FrontJob((batch.Start.x, batch.Start.y), batch.WinLo, batch.WinHi, (target.x, target.y), fd2, fp2, legHint, ClassifyFn);
                return false;
            }
            plan.frontRun = true; plan.front = fj.Result; plan.frontFacts = fj.Facts; plan.startH = fj.StartH;
            plan.frontWords = AIWindowLeg.BlockWords(fj.Facts, plan.toolShortSeen, frontToolShortExample == ObjectID.None ? "" : frontToolShortExample.ToString(), plan.damage, fj.Result.AllDrifted);   // 검수 M5: the damage said as before
            plan.frontWordsShape = AIWindowLeg.BlockWordsShape(fj.Facts, plan.toolShortSeen, frontToolShortExample == ObjectID.None ? "" : frontToolShortExample.ToString(), plan.damage, fj.Result.AllDrifted);
            if (batch.FillCaps != null)
            {
                int og = fs?.frontTally?.OverGround.Count ?? 0;
                plan.frontWords = FillFrontWords(plan.frontWords, fj.Facts, og);
                plan.frontWordsShape = FillFrontWordsShape(plan.frontWordsShape, fj.Facts, og);
            }
            if (fullRoute != null)
            {
                var start = (batch.Start.x, batch.Start.y);
                var t = (target.x, target.y);
                var verdict = AIWindowLeg.JudgeFullRoute(fullRoute, t, legHint, start, fj.Facts.Unknown, out double drift);
                plan.planDrift = drift;
                if (verdict == AIWindowLeg.FullRouteVerdict.RejectFog)
                {
                    if (fj.Result.UnseenFound && fj.UnseenRoute != null && fj.UnseenRoute.Count > 0)
                    {
                        found = fj.UnseenRoute;
                        plan.partial = true;
                        plan.gate = new int2(fj.Result.UnseenTile.x, fj.Result.UnseenTile.y);
                        plan.estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(fj.Result.UnseenTile, t));
                        plan.edgeRoute = frontSecond;
                        plan.legTurned = fj.Result.UnseenTurned;
                        plan.legTaboo = fj.Result.Tabooed;
                        plan.gateScore = oldGate.Score;
                        plan.planDrift = fj.Result.UnseenPlanDrift;
                        plan.gateFront = true;
                        plan.nearFront = oldInside;
                        plan.FrontAtEdge = fj.Result.UnseenAtEdge;
                    }
                    else
                    {
                        found = new List<(int x, int y)>(0);
                        plan.partial = true;
                        plan.noCloser = true;
                        plan.gate = batch.Start;
                        plan.estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(start, t));
                    }
                }
                else
                {
                    found = fullRoute;
                    if (verdict == AIWindowLeg.FullRouteVerdict.ConfirmedDetour)
                        plan.front.ConfirmedDetour = true;
                }
                fullRoute = null;
                return true;
            }
            // farleg F1: a front gate is the leg — a far target's (D1), or an inside target's whose side is unseen ground (D5)
            if (fj.Result.Found && fj.Route != null && fj.Route.Count > 0 && (!oldInside || fj.Result.Unseen))   // 검수 M1: D5 by the gate's own fact (unseen ground next to it), not the window's count
            {
                var t = (target.x, target.y);
                found = fj.Route;
                plan.partial = true; plan.gate = new int2(fj.Result.Tile.x, fj.Result.Tile.y);
                plan.estRestTiles = (int)Math.Min(int.MaxValue, AIWindowLeg.H(fj.Result.Tile, t));
                plan.edgeRoute = frontSecond; plan.legTurned = fj.Result.Turned; plan.legTaboo = fj.Result.Tabooed;
                plan.gateScore = oldGate.Score; plan.planDrift = fj.Result.PlanDrift;
                plan.gateFront = true; plan.nearFront = oldInside;
                plan.FrontAtEdge = fj.Result.AtEdge;
                if (!oldInside) batch.FarPlans++;
                // crossfill2 검수5 I1 (HEAD 결정 2026-11-25): a pocket's leg (ShutLeg: Gate.Open false) keeps the old edge gate's leg of this search
                // beside it (OldLeg's route; built at the end: TunnelPlan.edgeLeg) — the retreats take it (TunnelPlan.RetreatLeg)
                if (!fj.Result.Open && !oldInside && oldGate.Found)
                {
                    var er = AIWindowLeg.Route((batch.Start.x, batch.Start.y), oldGate.Tile, oldSecond ? fp2 : fp1);
                    if (er != null && er.Count > 0) { shutEdge = er; shutEdgeDrift = AIWindowLeg.RouteDrift(er, t, fj.Best); }
                }
                return true;
            }
            OldLeg();
            if (found != null && plan.partial) plan.planDrift = AIWindowLeg.RouteDrift(found, (target.x, target.y), fj.Best);
            // farleg F1 (D3): a far target with no front gate stays a choice — the old gate's leg kept, the facts said (FarNote); a dig
            // walk stops at once (D2: TunnelSkill.TripLeg)
            if (found != null && plan.partial) { plan.noCloser = true; plan.oldAway = AITrip.Dist((plan.gate.x, plan.gate.y), (target.x, target.y)) > fj.StartH; }   // 검수 M5: "away" said only when it is
            return true;
        }
        private string FillFrontWords(string words, AIWindowLeg.Facts f, int overGround)
        {
            if (f.Water > 0)
            {
                var w = new List<string>(4);
                var tally = fs?.frontTally;
                int nw = tally?.WaterN ?? 0, np = tally?.PitN ?? 0, nl = tally?.LavaN ?? 0;
                if (nw + np + nl > 0)
                    w.AddRange(AIFillCross.UnfilledParts(nw, AIFillCross.FrontFillTally.TopWhy(tally.WaterWhy), np, AIFillCross.FrontFillTally.TopWhy(tally.PitWhy), nl, AIFillCross.FrontFillTally.TopWhy(tally.LavaWhy), true));
                else if (f.Water - overGround > 0)
                    w.Add($"목표 쪽 메우지 않은 물·구덩이 {f.Water - overGround}칸");
                if (overGround > 0) w.Add($"목표 쪽 바닥 위 물 {overGround}칸(지나갈 수 없고 메우면 벽이 섬)");
                words = words.Replace($"목표 쪽 물·구덩이 {f.Water}칸", string.Join("; ", w));
            }
            return words;
        }
        private string FillFrontWordsShape(string words, AIWindowLeg.Facts f, int overGround)
        {
            if (f.Water > 0)
            {
                var w = new List<string>(4);
                var tally = fs?.frontTally;
                int nw = tally?.WaterN ?? 0, np = tally?.PitN ?? 0, nl = tally?.LavaN ?? 0;
                if (nw + np + nl > 0)
                    w.AddRange(AIFillCross.UnfilledPartsShape(nw, AIFillCross.FrontFillTally.TopWhy(tally.WaterWhy), np, AIFillCross.FrontFillTally.TopWhy(tally.PitWhy), nl, AIFillCross.FrontFillTally.TopWhy(tally.LavaWhy), true));
                else if (f.Water - overGround > 0)
                    w.Add("목표 쪽 메우지 않은 물·구덩이 #칸");
                if (overGround > 0) w.Add("목표 쪽 바닥 위 물 #칸(지나갈 수 없고 메우면 벽이 섬)");
                words = words.Replace("목표 쪽 물·구덩이 #칸", string.Join("; ", w));
            }
            return words;
        }
        // what an unsettled tile next to the settled ground is (only tiles the search asked: no new read)
        private AIWindowLeg.Block FrontClassify(int x, int y)
        {
            if (!batch.TryFact(new int2(x, y), out var f) || !f.Known) return AIWindowLeg.Block.Unknown;
            if (f.Wall || f.Break == PathBreak.RootTile)
            {
                if (f.Immune) return AIWindowLeg.Block.Immune;
                if (f.Tileset == AIMapWhy.UnknownTileset) return AIWindowLeg.Block.Unknown;
                if (batch.CostOf(f, plan.damage) >= 0) return AIWindowLeg.Block.Other;   // a wall closed for this plan (walk only, explosive, edge, someone else's)
                if (frontToolShortExample == ObjectID.None) frontToolShortExample = f.Object;
                if (f.WallOk && f.Red > 0) frontToolShortRed = frontToolShortRed == 0 ? f.Red : math.min(frontToolShortRed, f.Red);
                if (frontToolShortTiles == null) frontToolShortTiles = new List<(int x, int y)>(16);
                if (frontToolShortTiles.Count < 16) frontToolShortTiles.Add((x, y));
                return AIWindowLeg.Block.ToolShort;
            }
            if (f.Blocked) return AIWindowLeg.Block.Other;
            if (!f.Walkable && (f.Break == PathBreak.None || f.Break == PathBreak.Fill)) { NoteFillWhy(x, y, f.Fill, f.WaterOverGround); return AIWindowLeg.Block.Water; }
            return AIWindowLeg.Block.Other;
        }
        private int AvoidPenaltyAt(int x, int y)
        {
            int p = batch.AvoidPenalty(x, y);
            var extra = extraAvoidZones;
            if (extra == null || extra.Length == 0) return p;
            for (int i = 0; i < extra.Length; i++)
            {
                var z = extra[i];
                int ep = AIWayRules.AvoidTilePenalty(z.x, z.y, z.r, x, y, batch.Start.x, batch.Start.y);
                if (ep > 0) return p + ep;
            }
            return p;
        }
        private long RouteCost(List<(int x, int y)> route)
        {
            long c = 0;
            foreach (var q in route)
            {
                if (!batch.TryFact(new int2(q.x, q.y), out var f)) return -1;
                int step = walkOnly ? f.Cost : batch.CostOf(f, plan.damage);
                if (step >= 0) step += AvoidPenaltyAt(q.x, q.y);
                c += step;
            }
            return c;
        }

        // The tiles this search asked the cost of, in the order first asked (a never-cleared HashSet enumerates in insertion
        // order). A merged search: its separate search's set, built once from the shared expansion's records when the
        // search finished (mergesearch-review 1: a HashSet, no allocation per call). Read only.
        // alloc1 A3: built at the first read (the shared expansions only grow: the prefix it reads is the one at the finish)
        // A pooled single search's set can be read until ReleaseSearch; after it a read throws.
        internal IReadOnlyCollection<int2> Visited
        {
            get
            {
                if (merged == null || !mergedFinished) return search == null ? NoTiles : visited ?? throw new ObjectDisposedException(nameof(PlanJob));
                if (mergedVisited == null)
                {
                    mergedVisited = new HashSet<int2>();
                    foreach (var t in merged.Visited()) mergedVisited.Add(new int2(t.x, t.y));
                }
                return mergedVisited;
            }
        }

        private int Cost(int2 t)
        {
            var f = batch.Fact(t);
            if (walkOnly) { if (visited.Add(t) && !f.Known) unknown++; if (f.Solid || f.Cost < 0) return -1; return f.Cost + AvoidPenaltyAt(t.x, t.y); }
            if (!allowEdge && batch.IsProtectedRoot(t, f)) { visited.Add(t); return -1; }
            int cost = batch.CostOf(f, plan.damage);   // AIPathBreak (검수 작은 것 6·7: objects by the weapon, shared by their tiles)
            if (noExplosive && f.Wall && cost >= 0 && ExplosiveObj(f.Object)) { sawExplosive = true; visited.Add(t); return -1; }   // no way through an explosive wall
            if (noFill && f.Break == PathBreak.Fill) { visited.Add(t); return -1; }   // crossfill X2 (3-3): the fill tiles closed
            if (waterGuard?.Banned(t.x, t.y) == true && f.Break == PathBreak.Fill) { visited.Add(t); return -1; }
            if (banFill != null && f.Break == PathBreak.Fill && cost >= 0 && banFill(t, f.Fill)) { visited.Add(t); return -1; }
            if (closeWall != null && f.Wall && cost >= 0 && closeWall(t, f.Object)) { visited.Add(t); return -1; }
            if (visited.Add(t))
            {
                if (!f.Known) unknown++;
                else if (f.Immune) immuneWalls.Add(t);
                else if ((f.Wall || f.Break == PathBreak.RootTile) && f.Tileset == AIMapWhy.UnknownTileset) unknown++;
                else if (f.Wall && cost < 0)
                {
                    toolShort.Add(t);
                    if (plan.toolShortExample == ObjectID.None) plan.toolShortExample = f.Object;
                    if (f.WallOk) plan.toolShortRed = plan.toolShortRed == 0 ? f.Red : math.min(plan.toolShortRed, f.Red);
                }
            }
            if (cost >= 0) cost += AvoidPenaltyAt(t.x, t.y);
            return cost;
        }

        private bool ExplosiveObj(ObjectID obj)
        {
            if (obj == ObjectID.None) return false;
            if (!explosiveObj.TryGetValue(obj, out bool x)) { try { x = AIWallData.IsExplosive(server, obj); } catch { x = false; } explosiveObj[obj] = x; }
            return x;
        }

        private bool OpensEdgeAt(int x, int y) => !allowEdge && batch.OpensEdge(new int2(x, y));
        private int HitsAt(int x, int y) => batch.TryFact(new int2(x, y), out var f) ? Hits(f) : 0;

        public void BeginValidation() { if (batchReleased) return; batch.BeginValidation(); }
        public bool StepValidation(int workBudget)
        {
            if (batchReleased) { LastValidationWork = 0; if (Changed) Result = null; return true; }
            bool done = batch.StepValidation(workBudget);
            LastValidationWork = batch.LastStepWork;
            if (Changed) Result = null;
            return done;
        }

        private void ReadSearchResult()
        {
            if (sharedSearch != null)
            {
                found = sharedSearch.Result;
                plan.edgeRoute = sharedSearch.UsedEdge; plan.edgeClosed = sharedSearch.EdgeClosed;
                plan.firstCapped = sharedSearch.FirstCapped; plan.passes = sharedSearch.Passes;
                allCapped = sharedSearch.AllCapped;
                ms1 = sharedSearch.Ms1; ms2 = sharedSearch.Ms2;
                plan.sharedSearch = true;
                plan.toolShortSeen = sharedSearch.Trees.ToolShortCount;
                plan.toolShortRed = sharedSearch.Trees.ToolShortRed;
                plan.toolShortExample = sharedSearch.Trees.ToolShortExample;
                unknown = sharedSearch.Trees.Unknown;
                immuneWallN = sharedSearch.Trees.ImmuneWalls;
            }
            else if (merged != null)
            {
                found = merged.Result;
                plan.edgeRoute = merged.UsedEdge; plan.edgeClosed = merged.EdgeClosed;
                plan.firstCapped = merged.FirstCapped; plan.passes = merged.Passes;
                allCapped = merged.AllCapped;
                ms1 = merged.Ms1; ms2 = merged.Ms2;
                var facts = merged.Facts;
                unknown = facts.Unknown; toolShortN = facts.ToolShort; immuneWallN = facts.Immune;
                if (!walkOnly)
                {
                    plan.toolShortRed = facts.Red;
                    if (facts.HasExample || facts.ToolShort > 0) plan.toolShortExample = (ObjectID)facts.Example;
                }
                plan.toolShortSeen = toolShortN;
                mergedFinished = true;
                if (merged.FromExisting) batch.MergeFromExisting++;
                batch.MergeSingleExpanded += merged.SingleExpanded;
            }
            else
            {
                found = search.Result;
                plan.edgeRoute = search.UsedEdge; plan.edgeClosed = search.EdgeClosed;
                plan.firstCapped = search.FirstCapped; plan.passes = search.Passes;
                allCapped = search.AllCapped;
                ms1 = search.Ms1; ms2 = search.Ms2;
                toolShortN = toolShort.Count;
                immuneWallN = immuneWalls.Count;
                plan.toolShortSeen = toolShortN;
            }
        }

        private void FinishSearch()
        {
            plan.searchMs = (float)searchTime.Elapsed.TotalMilliseconds;
            int passes = plan.passes;
            if (plan.edgeClosed > 0)
            {
                string result = $"{(plan.edgeRoute ? (plan.firstCapped ? "the first pass hit its search cap, the second opens them" : "no way without them, the second pass opens them") : found == null ? (allCapped ? "not found within the search (cap)" : "no way either way") : "a way without them")}" +
                    $" ({(plan.sharedSearch ? "shared search observed edge walls" : "edge walls met")} {plan.edgeClosed})" +
                    (plan.partial ? $" [window first leg to ({plan.gate.x},{plan.gate.y}), rest ~{plan.estRestTiles}]" : "");
                AIPlaceGoal.LogChangedBy($"tunnel:{target.x},{target.y}", result,
                    $"TUNNEL: plan to ({target.x},{target.y}) ({(plan.sharedSearch ? "shared tree query; tree times cumulative" : "cache miss")}) with the edge walls closed: passes {passes} ({ms1:F1} ms{(passes == 2 ? $" + {ms2:F1} ms" : "")}); {result}");
            }
            // a search stopped at its cap: the tool-short walls it saw are not known to be on the target's way (no reduction from them)
            if (found == null && allCapped) plan.toolShortRed = 0;
            if (found == null && !allCapped)
            {
                bool front = plan.frontRun && plan.front.Settled > 0;
                bool clearRed = front ? !(plan.frontFacts.ToolShort > 0 && plan.frontFacts.Immune == 0) : immuneWallN > 0;
                plan.toolShortRed = clearRed ? 0 : (front ? frontToolShortRed : plan.toolShortRed);
            }
            LastToolShortRed = plan.toolShortRed;
            if (found == null)
            {
                BlockKind = strictEdge && plan.edgeClosed > 0 && !allCapped
                    ? AITunnelSearch.PlanBlockKind.BaseEdge
                    : noExplosive && sawExplosive && !allCapped
                    ? AITunnelSearch.PlanBlockKind.Explosive
                    : AITunnelSearch.PlanBlockKind.Other;
                if (strictEdge && plan.edgeClosed > 0 && !allCapped)
                {
                    UnseenBlocked = false;
                    reason = $"기지 둘레 벽을 열지 않고는 갈 수 없음(둘레 벽 {plan.edgeClosed}칸 닫힘)";
                    reasonShape = "기지 둘레 벽을 열지 않고는 갈 수 없음(둘레 벽 #칸 닫힘)";
                    return;
                }
                // farleg F1 (D4): what is on the target's side first — the unseen ground before a tool-short wall, and a tool-short wall
                // said to block only when it is on the target's side (the others: not on its side)
                if (plan.frontRun && plan.front.Settled > 0 && !allCapped)
                {
                    UnseenBlocked = plan.frontFacts.Unknown > 0;
                    bool unknownWalls = plan.sharedSearch && sharedSearch.Trees.UnknownWalls > 0;
                    if (!walkOnly && !UnseenBlocked && BlockKind == AITunnelSearch.PlanBlockKind.Other
                        && plan.frontFacts.ToolShort > 0 && plan.frontFacts.Immune == 0 && plan.frontFacts.Water == 0 && !unknownWalls && frontToolShortRed > 0)
                    {
                        ConfirmedToolShort = true;
                        ConfirmedToolShortRed = frontToolShortRed;
                        ConfirmedToolShortTiles = frontToolShortTiles != null && frontToolShortTiles.Count > 0 ? frontToolShortTiles.ToArray() : null;
                    }
                    string head = plan.sharedSearch ? "공유 검색에서 관측한 범위에 뚫을 수 있는 경로 없음" : walkOnly ? "열린 아는 길 없음" : "뚫을 수 있는 길 없음";
                    reason = $"{head}: {plan.frontWords}";
                    reasonShape = $"{head}: {(string.IsNullOrEmpty(plan.frontWordsShape) ? plan.frontWords : plan.frontWordsShape)}";
                    if (plan.sharedSearch && sharedSearch.Trees.UnknownWalls > 0)
                    {
                        reason += $"; 벽 정보 미확인 {sharedSearch.Trees.UnknownWalls}칸";
                        reasonShape += "; 벽 정보 미확인 #칸";
                    }
                    return;
                }
                if (plan.sharedSearch)
                {
                    UnseenBlocked = unknown > 0;
                    if (!walkOnly && !allCapped && !UnseenBlocked && BlockKind == AITunnelSearch.PlanBlockKind.Other
                        && plan.toolShortSeen > 0 && immuneWallN == 0 && unknown == 0 && sharedSearch.Trees.UnknownWalls == 0 && plan.toolShortRed > 0)
                    {
                        ConfirmedToolShort = true;
                        ConfirmedToolShortRed = plan.toolShortRed;
                    }
                    reason = allCapped ? "공유 검색 상한 안에 경로를 찾지 못함(길 없음은 미확정)"
                        : "공유 검색에서 관측한 범위에 뚫을 수 있는 경로 없음";
                    reasonShape = reason;
                    if (plan.toolShortSeen > 0)
                    {
                        reason += $"; 도구 부족 벽 {plan.toolShortSeen}개 관측({plan.toolShortExample}, 추정 피해 {plan.damage})";
                        reasonShape += $"; 도구 부족 벽 #개 관측({plan.toolShortExample}, 추정 피해 #)";
                    }
                    if (immuneWallN > 0) { reason += $"; 피해 면역(보호) 벽 {immuneWallN}개 관측"; reasonShape += "; 피해 면역(보호) 벽 #개 관측"; }
                    if (unknown > 0) { reason += $"; 미관측 경계 {unknown}칸"; reasonShape += "; 미관측 경계 #칸"; }
                    if (sharedSearch.Trees.UnknownWalls > 0) { reason += $"; 벽 정보 미확인 {sharedSearch.Trees.UnknownWalls}칸"; reasonShape += "; 벽 정보 미확인 #칸"; }
                    return;
                }
                if (walkOnly)
                {
                    UnseenBlocked = !allCapped && unknown > 0;
                    reason = allCapped ? "이번 검색 예산 안에 열린 길을 찾지 못함(탐색 상한, 길 없음은 미확정)"
                        : unknown > 0 ? "열린 아는 길 없음(아직 못 본 곳을 지나야 함)" : "열린 아는 길 없음";
                    reasonShape = reason;
                    return;
                }
                // crossfill2 C1 (실기 P1 t=1484.2, D3 '무엇에 막혔는지 말함'): with fill caps, every kind that stopped the search is said —
                // the unseen ground, the water / pits not filled (and why), the tool-short walls; the tool-short words kept (AIOutcomes.ToolShortText)
                if (!allCapped && batch.FillCaps != null)
                {
                    UnseenBlocked = unknown > 0;
                    var parts = new List<string>();
                    var partShapes = new List<string>();
                    if (unknown > 0) { parts.Add($"아직 못 본 곳을 지나야 함(경계 {unknown}칸)"); partShapes.Add("아직 못 본 곳을 지나야 함(경계 #칸)"); }
                    int nw = 0, np = 0, nl = 0, overGround = 0;
                    string waterWhy = "", pitWhy = "", lavaWhy = "";
                    if (merged == null || material) foreach (var vt in Visited)
                    {
                        if (!batch.TryFact(vt, out var vf)) continue;
                        if (vf.WaterOverGround) overGround++;
                        else if (vf.Fill != FillKind.None && vf.Break != PathBreak.Fill)
                        {
                            string w = AIFillCross.WhyNot(batch.FillCaps, vf.Fill, batch.FillCaps.InBase != null && batch.FillCaps.InBase(vt.x, vt.y), batch.FillCaps.Banned?.Invoke(vt.x, vt.y) == true);
                            if (vf.Fill == FillKind.Water) { nw++; if (waterWhy == "" && w != "") waterWhy = w; }
                            else if (vf.Fill == FillKind.Pit) { np++; if (pitWhy == "" && w != "") pitWhy = w; }
                            else if (vf.Fill == FillKind.Lava) { nl++; if (lavaWhy == "" && w != "") lavaWhy = w; }
                        }
                    }
                    parts.AddRange(AIFillCross.UnfilledParts(nw, waterWhy, np, pitWhy, nl, lavaWhy, false));
                    partShapes.AddRange(AIFillCross.UnfilledPartsShape(nw, waterWhy, np, pitWhy, nl, lavaWhy, false));
                    if (overGround > 0) { parts.Add($"바닥 위 물 {overGround}칸(지나갈 수 없고 메우면 벽이 섬)"); partShapes.Add("바닥 위 물 #칸(지나갈 수 없고 메우면 벽이 섬)"); }   // crossfill2 C3
                    if (toolShortN > 0) { parts.Add($"도구 부족 벽 {toolShortN}개({plan.toolShortExample}, 추정 피해 {plan.damage})"); partShapes.Add($"도구 부족 벽 #개({plan.toolShortExample}, 추정 피해 #)"); }
                    if (immuneWallN > 0) { parts.Add($"피해 면역(보호) 벽 {immuneWallN}개"); partShapes.Add("피해 면역(보호) 벽 #개"); }
                    if (!walkOnly && !UnseenBlocked && BlockKind == AITunnelSearch.PlanBlockKind.Other
                        && toolShortN > 0 && immuneWallN == 0 && unknown == 0 && nw == 0 && np == 0 && nl == 0 && overGround == 0 && plan.toolShortRed > 0)
                    {
                        ConfirmedToolShort = true;
                        ConfirmedToolShortRed = plan.toolShortRed;
                        ConfirmedToolShortTiles = CopyToolShortTiles(toolShort);
                    }
                    reason = parts.Count == 0 ? "뚫을 수 있는 길 없음" : "뚫을 수 있는 길 없음: " + string.Join("; ", parts);
                    reasonShape = partShapes.Count == 0 ? "뚫을 수 있는 길 없음" : "뚫을 수 있는 길 없음: " + string.Join("; ", partShapes);
                    return;
                }
                UnseenBlocked = !allCapped && unknown > 0;
                if (!walkOnly && !allCapped && !UnseenBlocked && BlockKind == AITunnelSearch.PlanBlockKind.Other
                    && toolShortN > 0 && immuneWallN == 0 && unknown == 0 && plan.toolShortRed > 0)
                {
                    ConfirmedToolShort = true;
                    ConfirmedToolShortRed = plan.toolShortRed;
                    ConfirmedToolShortTiles = CopyToolShortTiles(toolShort);
                }
                reason = allCapped ? $"이번 검색 예산 안에 경로를 찾지 못함(탐색 상한, 길 없음은 미확정); 관측한 도구 부족 벽 {toolShortN}개"
                    : toolShortN > 0 && immuneWallN > 0 ? $"뚫을 수 있는 길 없음: 도구 부족 벽 {toolShortN}개({plan.toolShortExample}, 추정 피해 {plan.damage}); 피해 면역(보호) 벽 {immuneWallN}개로 막힘"
                    : toolShortN > 0 ? $"뚫을 수 있는 길 없음: 도구 부족 벽 {toolShortN}개({plan.toolShortExample}, 추정 피해 {plan.damage})로 막힘"
                    : immuneWallN > 0 ? $"뚫을 수 있는 길 없음: 피해 면역(보호) 벽 {immuneWallN}개로 막힘"
                    : unknown > 0 ? "뚫을 수 있는 길 없음: 아직 못 본 곳을 지나야 함" : "뚫을 수 있는 길 없음";
                reasonShape = allCapped ? "이번 검색 예산 안에 경로를 찾지 못함(탐색 상한, 길 없음은 미확정); 관측한 도구 부족 벽 #개"
                    : toolShortN > 0 && immuneWallN > 0 ? $"뚫을 수 있는 길 없음: 도구 부족 벽 #개({plan.toolShortExample}, 추정 피해 #); 피해 면역(보호) 벽 #개로 막힘"
                    : toolShortN > 0 ? $"뚫을 수 있는 길 없음: 도구 부족 벽 #개({plan.toolShortExample}, 추정 피해 #)로 막힘"
                    : immuneWallN > 0 ? "뚫을 수 있는 길 없음: 피해 면역(보호) 벽 #개로 막힘"
                    : unknown > 0 ? "뚫을 수 있는 길 없음: 아직 못 본 곳을 지나야 함" : "뚫을 수 있는 길 없음";
                return;
            }
            BlockKind = AITunnelSearch.PlanBlockKind.None;
            UnseenBlocked = false;
            ConfirmedToolShort = false;
            ConfirmedToolShortRed = 0;
            ConfirmedToolShortTiles = null;
        }

        private static (int x, int y)[] CopyToolShortTiles(HashSet<int2> src)
        {
            if (src == null || src.Count == 0) return null;
            int n = math.min(16, src.Count);
            var arr = new (int x, int y)[n];
            int idx = 0;
            foreach (var t in src)
            {
                if (idx >= n) break;
                arr[idx++] = (t.x, t.y);
            }
            return arr;
        }

        // Each call adds at most one route tile and inspects its wall/risk data, so long paths and alternatives
        // cannot turn the completion frame into a synchronous path-copy/metadata scan.
        private bool FillNext(TunnelPlan to, List<(int x, int y)> route)
        {
            if (fillIndex >= route.Count) return false;
            var q = route[fillIndex++];
            var t = new int2(q.x, q.y);
            to.path.Add(t);
            if (to.usesBoat && to.pathOnBoat[fillIndex - 1]) return true;
            bool known = batch.TryFact(t, out var f);
            if (known && f.DamageFloor) to.damageFloorTiles++;
            if (known && f.Solid)
            {
                if (f.Break == PathBreak.Fill) { if (ReferenceEquals(to.fills, TunnelPlan.NoFills)) to.fills = new List<(int2, FillKind)>(); to.fills.Add((t, f.Fill)); return true; }   // crossfill X2 (B1): a fill tile apart from the walls (S10: its own list now)
                // 검수 작은 것 6: a multi-tile object is broken once — its second tile on the way is not another obstacle
                if (f.Break == PathBreak.Object)
                    foreach (var b in to.breaks.Values)
                        if (b.kind == PathBreak.Object && b.e.Index == f.BreakIndex && b.e.Version == f.BreakVersion) return true;
                int hits = Hits(f);
                to.walls.Add((t, f.Object, hits));
                if (f.Break != PathBreak.None) to.breaks[t] = (f.Break, new Entity { Index = f.BreakIndex, Version = f.BreakVersion });   // AIPathBreak
                to.totalHits += hits;
                if (fillRisk == "" && f.Explosive) fillRisk = AIWallData.RiskText(server, f.Object);
            }
            return true;
        }
    }
}
