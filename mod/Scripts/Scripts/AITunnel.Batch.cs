using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AITunnel
{
    internal sealed class MaterialPlans : IDisposable
    {
        private PlanBatch batch;
        internal bool Closed { get; private set; }

        private void DropBatch() { batch?.Release(); batch = null; }
        public void Dispose() { Closed = true; DropBatch(); }

        internal PlanJob Run(World server, Entity player, int2 target)
        {
            if (Closed) throw new ObjectDisposedException(nameof(MaterialPlans));
            PlanBatch capture = null;
            PlanJob job = null;
            try
            {
                bool reuse;
                if (batch != null && batch.CanFastReuseSameFrame(server, player))
                {
                    reuse = true;
                    job = batch.BeginMaterialFastReuse(target);
                }
                else
                {
                    capture = new PlanBatch(server, player, null, checkMovement: true, pooled: true);
                    while (!capture.StepCapture(4096)) { }
                    reuse = batch != null;
                    if (!(batch ?? capture).TryBeginMaterial(capture, target, out job))
                    {
                        DropBatch();
                        job = new PlanJob(capture, target, -1, false, validateOnCompletion: true, useShared: false);
                        job.RunUntilDone();
                        return job;
                    }
                    if (!reuse) { batch = capture; capture = null; }
                }

                int red = LastToolShortRed;
                var block = LastBlockKind;
                bool unseen = LastUnseenBlocked;
                job.RunUntilDone();
                if (!job.Changed) return job;
                if (!reuse) { DropBatch(); return job; }

                Dispose();
                LastToolShortRed = red;
                LastBlockKind = block;
                LastUnseenBlocked = unseen;
                job = new PlanJob(new PlanBatch(server, player, null, true, pooled: true), target, -1, false, true, false, ownsBatch: true);
                try { job.RunUntilDone(); }
                finally { job.Abandon(); }
                return job;
            }
            catch
            {
                job?.Abandon();
                Dispose();
                throw;
            }
            finally { capture?.Release(); }
        }
    }

    // Main-thread only. Lazy facts span an observation interval, without an atomic world/epoch guarantee.
    // The owner withholds every batch result until the unique read set validates without Changed.
    public sealed class PlanBatch
    {
        internal readonly World server;
        internal readonly Entity player;
        private readonly float3? capturedPos;
        private readonly bool checkMovement;
        private AITileReader tr;
        private int capturePhase, pendingJobs, searchPhase;
        private bool validationStarted;
        private readonly Dictionary<(int damage, bool allowEdge), SharedTrees> sharedTrees = new Dictionary<(int, bool), SharedTrees>();
        public bool SearchesReady => searchPhase == 2;
        public int SearchCount { get; private set; }
        public long ExpandedTotal { get; private set; }
        public int CapturedTileCount => tileFacts?.Count ?? capturedAtRelease;
        internal bool edgeActive;
        private int edgeVer;
        private bool usesEdgePolicy;
        private bool breachFloor;
        internal int Damage, MiningEffect;
        internal string DamageNote;
        internal int BreakDamage; internal string BreakNote = "";   // 검수 작은 것 7: natural objects are broken with the attack weapon
        internal int RootDamage; internal string RootNote = "";     // 가방상자 실기결함 1: a big root is cut with a mining tool (no beam weapon)
        private HashSet<int2> objBlocked;
        private HashSet<int2> objOccupied;
        private Dictionary<int2, AIObjects.Breakable> breakables;   // 2026-11-08 (AIPathBreak): natural objects the route may break
        private readonly Dictionary<int, (bool ok, int hp, int red, ObjectID obj)> wallInfo = new Dictionary<int, (bool, int, int, ObjectID)>();
        private readonly Dictionary<int, (bool ok, int hp, int red, ObjectID obj)> rootInfo = new Dictionary<int, (bool, int, int, ObjectID)>();
        private readonly Dictionary<ObjectID, bool> explosiveRisk = new Dictionary<ObjectID, bool>();
        internal struct TileFact : IEquatable<TileFact>
        {
            public bool Known, Seen, Wall, Immune, Walkable, WalkDoor, Blocked, DoorThere, WallOk, Explosive;
            public byte Mapped, MapWhy;
            public int Tileset, Hp, Red, Cost;
            public ObjectID Object;
            public PathBreak Break; public int BreakIndex, BreakVersion, BreakSpan;
            public FillKind Fill;
            public bool WaterOverGround, NavWater, SeaWater, HasOwnBoatAt;
            public bool DamageFloor;
            public bool Solid => Wall || Break != PathBreak.None;
            public bool Equals(TileFact other) => Break == other.Break && BreakIndex == other.BreakIndex && BreakVersion == other.BreakVersion && BreakSpan == other.BreakSpan && Fill == other.Fill && NavWater == other.NavWater && SeaWater == other.SeaWater && HasOwnBoatAt == other.HasOwnBoatAt && WaterOverGround == other.WaterOverGround && DamageFloor == other.DamageFloor &&
                Known == other.Known && Seen == other.Seen && Wall == other.Wall && Immune == other.Immune && Mapped == other.Mapped && MapWhy == other.MapWhy &&
                Walkable == other.Walkable && WalkDoor == other.WalkDoor && Blocked == other.Blocked &&
                DoorThere == other.DoorThere && WallOk == other.WallOk && Explosive == other.Explosive && Tileset == other.Tileset &&
                Hp == other.Hp && Red == other.Red && Cost == other.Cost &&
                Object == other.Object;
        }
        // alloc1 A1: the tile tables of a pooled batch come from TileScratch and go back at Release (cleared, capacity kept).
        // Read by key only (tileFacts, edgeFacts) or in insertion order from an empty list (readTiles): the same as new ones.
        private Dictionary<int2, TileFact> tileFacts;
        private List<int2> readTiles;
        private Dictionary<int2, bool> edgeFacts;
        private Dictionary<int2, bool> rootEdgeFacts;
        private TileScratch scratch;
        private readonly bool forFrontier;
        private int capturedAtRelease;
        public bool Released { get; private set; }
        internal sealed class TileScratch
        {
            internal readonly Dictionary<int2, TileFact> Facts = new Dictionary<int2, TileFact>();
            internal readonly List<int2> Read = new List<int2>();
            internal readonly Dictionary<int2, bool> Edge = new Dictionary<int2, bool>();
            internal readonly Dictionary<int2, bool> RootEdge = new Dictionary<int2, bool>();
            internal readonly Dictionary<int2, int> Costs = new Dictionary<int2, int>();   // A7: the first shared trees' cost table
            internal bool CostsTaken;
            /// <summary>Idle pool caps: windowed batches keep up to PoolMax tables (<= KeepMaxTiles); frontier batches use a separate smaller pool.</summary>
            internal const int PoolMax = 4, KeepMaxTiles = 1 << 14;
            internal const int FrontierPoolMax = 4, FrontierKeepMaxTiles = 1 << 17;
            static readonly Stack<TileScratch> _pool = new Stack<TileScratch>();
            static readonly Stack<TileScratch> _frontierPool = new Stack<TileScratch>();
            internal static int Pooled => _pool.Count;
            internal static int FrontierPooled => _frontierPool.Count;
            internal static long Taken, Reused, FrontierTaken, FrontierReused;   // diagnostics (tests)
            internal static TileScratch Take() { Taken++; if (_pool.Count > 0) { Reused++; return _pool.Pop(); } return new TileScratch(); }
            internal static TileScratch TakeForFrontier() { FrontierTaken++; if (_frontierPool.Count > 0) { FrontierReused++; return _frontierPool.Pop(); } return new TileScratch(); }
            internal static void Give(TileScratch s)
            {
                int n = s.Read.Count;
                s.Facts.Clear(); s.Read.Clear(); s.Edge.Clear(); s.RootEdge.Clear(); s.Costs.Clear(); s.CostsTaken = false;
                if (n > KeepMaxTiles || _pool.Count >= PoolMax || _pool.Contains(s)) return;
                _pool.Push(s);
            }
            internal static void GiveForFrontier(TileScratch s)
            {
                int n = s.Read.Count;
                s.Facts.Clear(); s.Read.Clear(); s.Edge.Clear(); s.RootEdge.Clear(); s.Costs.Clear(); s.CostsTaken = false;
                if (n > FrontierKeepMaxTiles || _frontierPool.Count >= FrontierPoolMax || _frontierPool.Contains(s)) return;
                _frontierPool.Push(s);
            }
            internal static void ClearPool() { _pool.Clear(); _frontierPool.Clear(); }
        }
        /// <summary>alloc1 A1·A2: the owner (the preparation) is done with this batch: its tile tables and its merged expansions'
        /// parts go back to their pools. Once; nothing of the batch may be read after it (its tables are gone: a read throws).
        /// The counts the PREP line reads (CapturedTileCount, MergeSummary) stay.</summary>
        public void Release()
        {
            if (Released) return;
            Released = true;
            objOccupied = null;
            avoidZones = null; capturedAvoidFor = null;
            foreach (var g in mergeGroups.Values) g.Release();
            foreach (var t in sharedTrees.Values) t.Release();
            for (int i = searching.Count - 1; i >= 0; i--) searching[i].ReleaseSearch();
            if (scratch == null) return;
            capturedAtRelease = tileFacts.Count;
            var s = scratch; scratch = null;
            tileFacts = null; readTiles = null; edgeFacts = null; rootEdgeFacts = null;
            if (forFrontier) TileScratch.GiveForFrontier(s);
            else TileScratch.Give(s);
        }
        // The jobs whose pooled search tables are out: a job dropped before its end gives them back at Release.
        private readonly List<PlanJob> searching = new List<PlanJob>();
        internal void SearchTaken(PlanJob job) => searching.Add(job);
        internal void SearchReturned(PlanJob job) => searching.Remove(job);
        internal static Func<int> FrameClock;
        private int capturedFrame = -1, capturedMapRev = -1, validatedCount;
        private int validationPhase, validationIndex;
        public bool Ready { get; private set; }
        public float3 Position { get; private set; }
        public int2 Start { get; private set; }
        public bool Changed { get; private set; }
        public string Reason { get; private set; } = "";
        public bool ValidationCompleted { get; private set; }
        public int LastStepWork { get; private set; }

        // 모드성능 S4 (설계 2-A, AIWindowLeg): every search of this batch (the shared trees, the merged expansions, the single searches)
        // stays in the window Start ± WindowRadius, so the tiles it reads (and validates) are at most (2R+1)². A far target gets a
        // first leg (TunnelPlan.partial). WindowOff: TEST ONLY (Tools/merge-search-tests sets it by reflection), the old unbounded searches, read when a
        // batch is made. FarPlans / WindowCuts: this batch's first legs / inside targets cut by the window (PREP far=).
        public static bool WindowOff;
        public int WindowRadius { get; }
        internal (int x, int y) WinLo = (int.MinValue, int.MinValue), WinHi = (int.MaxValue, int.MaxValue);
        public int FarPlans { get; internal set; }
        public int WindowCuts { get; internal set; }
        // crossfill X2 (2026-11-24 물건너기 설계 3-1, M9): what this batch may fill — the bag's fill items and the bases' range, read once
        // when the batch is captured (FillCapsFor: the game's AIFillCrossGame.Capture, set by AIDecisions with the switch; null: none, every
        // tile as before). The tiles' kinds and the base test are asked of this value only (no read per tile).
        public static Func<World, Entity, float3, FillCaps> FillCapsFor;
        private Func<World, Entity, float3, FillCaps> capturedCapsFor;
        public FillCaps FillCaps { get; private set; }
        public static Func<(int x, int y, int r)[]> AvoidZonesFor;
        private Func<(int x, int y, int r)[]> capturedAvoidFor;
        private (int x, int y, int r)[] avoidZones;

        internal PlanBatch(World server, Entity player, float3? capturedPos, bool checkMovement, bool pooled = false, bool forFrontier = false)
        {
            this.server = server; this.player = player; this.capturedPos = capturedPos; this.checkMovement = checkMovement;
            this.forFrontier = forFrontier;
            WindowRadius = WindowOff ? 0 : AIWindowLeg.Radius;
            Pooled = pooled;
            var s = pooled ? (forFrontier ? TileScratch.TakeForFrontier() : TileScratch.Take()) : new TileScratch();
            if (pooled) scratch = s;
            tileFacts = s.Facts; readTiles = s.Read; edgeFacts = s.Edge; rootEdgeFacts = s.RootEdge;
        }

        // Captures a single-step pooled snapshot for frontier search sharing ReadFact and CostOf, optionally reusing or capturing FillCaps.
        internal static PlanBatch ForFrontier(World server, Entity player, bool allowEdge, bool useFillCaps = true, FillCaps existingFillCaps = null)
        {
            var b = new PlanBatch(server, player, null, false, pooled: true, forFrontier: true);
            try
            {
                b.Position = AIBody.Pos(server, player);
                b.Start = AIEdge.StandTile(server, b.Position);
                b.edgeActive = !allowEdge && AIEdge.AnyPlanActive;
                b.edgeVer = AIEdge.PlanMutationVer;
                b.breachFloor = AIMoveTacticClient.IsBreachFloorActiveForCurrent();
                b.Damage = PlannedDamage(server, player, out b.MiningEffect, out b.DamageNote);
                bool canRoot = AIBody.CanHold(server, player, true, out _, out _, wall: false);
                b.RootDamage = canRoot ? PlannedDamage(server, player, out _, out b.RootNote, wall: false) : 0;
                bool canBreak = AIBody.CanHitObject(server, player, out _, out _);
                b.BreakDamage = canBreak ? PlannedBreakDamage(server, player, b.RootDamage, out b.BreakNote) : 0;
                try { b.objBlocked = AIObjects.BlockedInView(server, player, out _); b.objOccupied = AIObjects.OccupiedInView(server, player); b.breakables = AIObjects.BreakableInView(server, player); }
                catch { b.objBlocked = new HashSet<int2>(); b.objOccupied = null; b.breakables = null; }
                if (useFillCaps)
                {
                    if (existingFillCaps != null) b.FillCaps = existingFillCaps;
                    else if (FillCapsFor != null)
                    {
                        try { b.FillCaps = FillCapsFor(server, player, b.Position); }
                        catch { b.FillCaps = null; }
                    }
                    else b.FillCaps = null;
                }
                else b.FillCaps = null;
                if (b.FillCaps?.RidingBoat == true) b.Start = new int2((int)Math.Round(b.Position.x), (int)Math.Round(b.Position.z));
                b.capturedAvoidFor = AvoidZonesFor;
                if (b.capturedAvoidFor != null) { try { b.avoidZones = b.capturedAvoidFor(); } catch { b.avoidZones = null; } }
                b.Ready = true;
                return b;
            }
            catch
            {
                b.Release();
                throw;
            }
        }
        internal bool Pooled { get; }
        // alloc1 A7: the shared trees' cost table — the pooled one for the first damage of a pooled batch, else a new one
        internal Dictionary<int2, int> TakeCosts()
        {
            if (scratch == null || scratch.CostsTaken) return new Dictionary<int2, int>();
            scratch.CostsTaken = true; return scratch.Costs;
        }

        public bool StepCapture(int workBudget)
        {
            LastStepWork = 0;
            while (!Ready && LastStepWork < workBudget)
            {
                LastStepWork++;
                switch (capturePhase++)
                {
                    case 0:
                        Position = capturedPos ?? AIBody.Pos(server, player);
                        Start = AIEdge.StandTile(server, Position);
                        edgeActive = AIEdge.AnyPlanActive;
                        edgeVer = AIEdge.PlanMutationVer;
                        breachFloor = AIMoveTacticClient.IsBreachFloorActiveForCurrent();
                        if (WindowRadius > 0) { WinLo = AIWindowLeg.Lo((Start.x, Start.y), WindowRadius); WinHi = AIWindowLeg.Hi((Start.x, Start.y), WindowRadius); }
                        break;
                    case 1:
                        Damage = PlannedDamage(server, player, out MiningEffect, out DamageNote);
                        RootDamage = PlannedDamage(server, player, out _, out RootNote, wall: false);
                        BreakDamage = PlannedBreakDamage(server, player, RootDamage, out BreakNote);
                        break;
                    case 2:
                        try
                        {
                            if (checkMovement) { objBlocked = AIObjects.BlockedInView(server, player, out _); objOccupied = AIObjects.OccupiedInView(server, player); breakables = AIObjects.BreakableInView(server, player); }
                            else { breakables = new Dictionary<int2, AIObjects.Breakable>(); objBlocked = AIObjects.BlockedInViewAt(server, player, Position, breakables); objOccupied = AIObjects.OccupiedInViewAt(server, player, Position, objBlocked); }
                        }
                        catch { objBlocked = new HashSet<int2>(); objOccupied = null; breakables = null; MarkChanged("장애물 관측 실패"); }
                        // crossfill X2: the fill caps once (null with no hook: the test tools)
                        capturedCapsFor = FillCapsFor;
                        if (capturedCapsFor != null) { try { FillCaps = capturedCapsFor(server, player, Position); } catch { FillCaps = null; } }
                        if (FillCaps?.RidingBoat == true)
                        {
                            Start = new int2((int)Math.Round(Position.x), (int)Math.Round(Position.z));
                            if (WindowRadius > 0) { WinLo = AIWindowLeg.Lo((Start.x, Start.y), WindowRadius); WinHi = AIWindowLeg.Hi((Start.x, Start.y), WindowRadius); }
                        }
                        capturedAvoidFor = AvoidZonesFor;
                        if (capturedAvoidFor != null) { try { avoidZones = capturedAvoidFor(); } catch { avoidZones = null; } }
                        capturedFrame = FrameClock != null ? FrameClock() : -1;
                        capturedMapRev = AITravel.MapRev;
                        validatedCount = 0;
                        Ready = true;
                        break;
                }
            }
            return Ready;
        }

        // Prewarm both production-cost graphs before synchronous candidate consumers enter. Later queries
        // only reconstruct paths. TEST ONLY damage overrides own separately budgeted graph pairs.
        public bool StepSearches(int workBudget)
        {
            LastStepWork = 0;
            if (searchPhase == 2 || workBudget <= 0) return searchPhase == 2;
            if (!Ready) return false;
            if (validationStarted) throw new InvalidOperationException("Batch validation has already started.");
            BeginReadStep();
            var trees = Trees(Damage);
            while (searchPhase < 2 && LastStepWork < workBudget)
            {
                var tree = trees.Tree(searchPhase == 1);
                bool done = trees.Step(tree, workBudget - LastStepWork);
                LastStepWork += tree.LastStepWork;
                if (!done) return false;
                searchPhase++;
            }
            return searchPhase == 2;
        }

        public PlanJob BeginPlan(int2 target, int damageOverride = -1, bool allowEdge = false)
        {
            if (validationStarted) throw new InvalidOperationException("Batch validation has already started.");
            return new PlanJob(this, target, damageOverride, allowEdge, false, true);
        }

        // Small synchronous consumers can use the captured batch facts without warming the whole map.
        // The batch still owns final validation, just as it does for shared-tree plans.
        public PlanJob BeginSinglePlan(int2 target, int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1, (int x, int y, int r)[] extraAvoidZones = null)
        {
            if (validationStarted) throw new InvalidOperationException("Batch validation has already started.");
            return new PlanJob(this, target, damageOverride, allowEdge, false, false, walkOnly, noExplosive, closeWall, null, false, banFill, strictEdge, maxFills, extraAvoidZones: extraAvoidZones);
        }

        // Validated merged single plan for synchronous multi-stand callers sharing one batch across sequential stands.
        internal PlanJob BeginValidatedSyncPlan(int2 target, bool walkOnly = false)
        {
            if (Changed || Released || pendingJobs != 0) throw new InvalidOperationException("Sync batch cannot start a new plan.");
            validationStarted = false;
            ValidationCompleted = false;
            return new PlanJob(this, target, -1, false, validateOnCompletion: true, useShared: false, walkOnly: walkOnly, material: true);
        }

        internal bool CanFastReuseSameFrame(World server, Entity player)
        {
            if (FrameClock == null) return false;
            int fc = FrameClock();
            if (fc < 0 || fc != capturedFrame) return false;
            if (!Ready || Released || pendingJobs != 0 || Changed || !ValidationCompleted) return false;
            if (capturedCapsFor != null && FillCaps == null) return false;
            if (!ReferenceEquals(this.server, server) || this.player != player) return false;
            if (WindowRadius != (WindowOff ? 0 : AIWindowLeg.Radius)) return false;
            if (AITravel.MapRev != capturedMapRev) return false;
            if (!math.all(AIBody.Pos(server, player) == Position) || FillCaps?.RidingBoat != true && !math.all(AIEdge.StandTile(server, Position) == Start)) return false;
            if (AIEdge.AnyPlanActive != edgeActive || AIEdge.PlanMutationVer != edgeVer) return false;
            if (AIMoveTacticClient.IsBreachFloorActiveForCurrent() != breachFloor) return false;
            if (!ReferenceEquals(capturedCapsFor, FillCapsFor) || !ReferenceEquals(capturedAvoidFor, AvoidZonesFor)) return false;
            try
            {
                if (!ReferenceEquals(AIObjects.BlockedInView(server, player, out _), objBlocked) ||
                    !ReferenceEquals(AIObjects.OccupiedInView(server, player), objOccupied) ||
                    !ReferenceEquals(AIObjects.BreakableInView(server, player), breakables))
                    return false;
            }
            catch { return false; }
            int dmg = PlannedDamage(server, player, out int effect, out string note);
            if (dmg != Damage || effect != MiningEffect || note != DamageNote) return false;
            int rootDmg = PlannedDamage(server, player, out _, out string rootNote, wall: false);
            if (rootDmg != RootDamage || rootNote != RootNote) return false;
            int brkDmg = PlannedBreakDamage(server, player, rootDmg, out string brkNote);
            if (brkDmg != BreakDamage || brkNote != BreakNote) return false;
            return true;
        }

        internal PlanJob BeginMaterialFastReuse(int2 target)
        {
            ValidationCompleted = false;
            return new PlanJob(this, target, -1, false, validateOnCompletion: true, useShared: false, material: true);
        }

        internal bool TryBeginMaterial(PlanBatch capture, int2 target, out PlanJob job)
        {
            job = null;
            if (!Ready || Released || pendingJobs != 0 || Changed || capture.Changed ||
                (capture.capturedCapsFor != null && capture.FillCaps == null)) return false;
            if (!ReferenceEquals(this, capture) && (!ValidationCompleted || !SameMaterialInputs(capture))) return false;
            ValidationCompleted = false;
            job = new PlanJob(this, target, -1, false, validateOnCompletion: true, useShared: false, material: true);
            return true;
        }

        private bool SameMaterialInputs(PlanBatch other) =>
            ReferenceEquals(server, other.server) && player == other.player &&
            math.all(Position == other.Position) && math.all(Start == other.Start) &&
            WindowRadius == other.WindowRadius && WinLo == other.WinLo && WinHi == other.WinHi &&
            edgeActive == other.edgeActive && edgeVer == other.edgeVer && breachFloor == other.breachFloor &&
            Damage == other.Damage && MiningEffect == other.MiningEffect && DamageNote == other.DamageNote &&
            RootDamage == other.RootDamage && RootNote == other.RootNote &&
            BreakDamage == other.BreakDamage && BreakNote == other.BreakNote &&
            ReferenceEquals(objBlocked, other.objBlocked) && SameTileSet(objOccupied, other.objOccupied) && ReferenceEquals(breakables, other.breakables) &&
            ReferenceEquals(capturedCapsFor, other.capturedCapsFor) && SameFillCaps(FillCaps, other.FillCaps) &&
            ReferenceEquals(capturedAvoidFor, other.capturedAvoidFor) && SameAvoidZones(avoidZones, other.avoidZones);

        private static bool SameTileSet(HashSet<int2> a, HashSet<int2> b)
            => ReferenceEquals(a, b) || (a != null && b != null && a.Count == b.Count && a.SetEquals(b));

        private static bool SameAvoidZones((int x, int y, int r)[] a, (int x, int y, int r)[] b)
        {
            int na = a == null ? 0 : a.Length, nb = b == null ? 0 : b.Length;
            if (na != nb) return false;
            for (int i = 0; i < na; i++)
                if (a[i].x != b[i].x || a[i].y != b[i].y || a[i].r != b[i].r) return false;
            return true;
        }

        internal int AvoidPenalty(int x, int y)
        {
            var zones = avoidZones;
            if (zones == null || zones.Length == 0) return 0;
            for (int i = 0; i < zones.Length; i++)
            {
                var z = zones[i];
                int p = AIWayRules.AvoidTilePenalty(z.x, z.y, z.r, x, y, Start.x, Start.y);
                if (p > 0) return p;
            }
            return 0;
        }

        private static bool SameFillCaps(FillCaps a, FillCaps b)
        {
            if (a != null && b != null && (a.HasBagBoat != b.HasBagBoat || a.RidingBoat != b.RidingBoat
                || a.HasUnrecoveredInWindow != b.HasUnrecoveredInWindow || a.RemainingSeaFillBudget != b.RemainingSeaFillBudget)) return false;
            if (a == null || b == null) return a == b;
            if (a.BanHash != b.BanHash || a.Items.Count != b.Items.Count) return false;
            for (int i = 0; i < a.Items.Count; i++)
            {
                var x = a.Items[i]; var y = b.Items[i];
                if (x.Id != y.Id || x.N != y.N || x.Bridge != y.Bridge ||
                    x.OnWater != y.OnWater || x.OnPit != y.OnPit || x.OnLava != y.OnLava) return false;
            }
            return a.Can(FillKind.Water) == b.Can(FillKind.Water) && a.Can(FillKind.Pit) == b.Can(FillKind.Pit) &&
                a.Can(FillKind.Lava) == b.Can(FillKind.Lava);
        }

        internal SharedTrees Trees(int damage, bool allowEdge = false)
        {
            var key = (damage, allowEdge);
            if (!sharedTrees.TryGetValue(key, out var trees))
            {
                trees = new SharedTrees(this, damage, allowEdge);
                sharedTrees.Add(key, trees);
            }
            return trees;
        }
        internal void CountSearch() { SearchCount++; }

        // mergesearch (stall-share.md (e′)): the batch's single searches with the same inputs (planned damage, walk-only,
        // explosive walls closed) continue one expansion per graph (AITunnelMerge) instead of each searching from the
        // start again. Same results as the separate searches (Tools/merge-search-tests). MergeOff: TEST ONLY, the old way.
        public static bool MergeOff;
        // TEST ONLY: a finished single search keeps its asked tiles (PlanJob.Visited) instead of giving their sets back.
        public static bool KeepVisited;
        private readonly Dictionary<(int damage, bool walkOnly, bool noExplosive, bool noFill, bool allowEdge), MergeGroup> mergeGroups = new Dictionary<(int, bool, bool, bool, bool), MergeGroup>();   // crossfill X2 (M3): noFill its own group
        internal int MergeRequests, MergeExpansions, MergeFromExisting, MergeFallbacks;
        internal long MergeSingleExpanded;
        internal MergeGroup MergeGroupFor(int damage, bool walkOnly, bool noExplosive, bool noFill = false, bool allowEdge = false)
        {
            var key = (damage, walkOnly, noExplosive, noFill, allowEdge);
            if (!mergeGroups.TryGetValue(key, out var g)) mergeGroups.Add(key, g = new MergeGroup(this, damage, walkOnly, noExplosive, allowEdge) { noFill = noFill });
            return g;
        }
        // PREP: merge=requests/expansions/answered from an existing expansion/tiles expanded saved (the separate searches'
        // expansions minus the ones made)/cells the live expansions hold, ~MB (about 132 B a cell: mergesearch-review.md
        // measured 15.9 MB for one capped expansion); fallbacks (an edge-wall target, searched alone) only when any
        public const int MergeBytesPerCell = 132;
        public string MergeSummary()
        {
            long made = 0, cells = 0;
            foreach (var g in mergeGroups.Values) { made += g.Expanded; cells += g.AskedCells; }
            long mb = (cells * MergeBytesPerCell + (1 << 19)) >> 20;
            string s = $"{MergeRequests}/{MergeExpansions}/{MergeFromExisting}/{MergeSingleExpanded - made}/{cells}c~{mb}MB";
            return MergeFallbacks > 0 ? s + $" fb{MergeFallbacks}" : s;
        }
        internal bool StepTree(AITunnelSearch.SharedSearchJob tree, int workBudget)
        {
            int before = tree.ExpandedTiles;
            bool done = tree.Step(workBudget);
            ExpandedTotal += tree.ExpandedTiles - before;
            return done;
        }

        internal void RegisterJob(bool allowEdge) { pendingJobs++; usesEdgePolicy |= !allowEdge; }
        internal void FinishJob() { pendingJobs--; }
        internal void BeginReadStep() { tr = null; }
        // 검수 작은 것 6·7: a tile's hits and route cost. A natural object is broken with the attack weapon (BreakDamage)
        // and its break is shared by the tiles a way crosses (AIPathBreak.ObjectTileCost); walls and big roots use the
        // mining damage. One rule for the shared trees and the single plans.
        internal int HitsOf(TileFact f, int damage)
        {
            if (f.Immune) return 0;
            int d = AIPathBreak.TileDamage(f.Break, damage, Damage, RootDamage, BreakDamage);
            return f.WallOk && d > f.Red ? (int)math.ceil(f.Hp / (float)(d - f.Red)) : 0;
        }
        internal int CostOf(TileFact f, int damage)
        {
            if (f.Immune) return -1;
            if (!f.Solid) return f.Cost;
            if (f.Break == PathBreak.Fill) return f.Cost;
            return AIWayRules.BreakCost(f.Break, f.WallOk, f.Hp, f.Red, f.BreakSpan, damage, Damage, RootDamage, BreakDamage);
        }
        internal TileFact Fact(int2 t)
        {
            if (tileFacts.TryGetValue(t, out var f)) return f;
            f = ReadFact(t, objBlocked, objOccupied);
            tileFacts.Add(t, f); readTiles.Add(t);
            return f;
        }
        internal bool TryFact(int2 t, out TileFact f) => tileFacts.TryGetValue(t, out f);
        internal bool OpensEdge(int2 t)
        {
            if (edgeFacts.TryGetValue(t, out bool opens)) return opens;
            opens = edgeActive && tileFacts.TryGetValue(t, out var f) && f.Wall && AIEdge.OpensEdge(t);
            edgeFacts.Add(t, opens);
            return opens;
        }

        // Memoized check for protected base perimeter or door-side big roots, blocked across both search passes unless allowEdge is explicitly enabled.
        internal bool IsProtectedRoot(int2 t, in TileFact f)
        {
            if (!edgeActive || f.Break != PathBreak.RootTile) return false;
            if (rootEdgeFacts.TryGetValue(t, out bool prot)) return prot;
            prot = AIEdge.IsProtectedRoot(t);
            rootEdgeFacts.Add(t, prot);
            return prot;
        }

        private void PopulateWallFact(ref TileFact f, int tileset)
        {
            f.Wall = true;
            f.Tileset = tileset;
            if (tileset == AIMapWhy.UnknownTileset) return;
            if (!wallInfo.TryGetValue(tileset, out var wi))
            {
                bool ok = AIWallData.TryGet(server, tileset, out int hp, out int red, out ObjectID obj);
                wi = (ok, hp, red, obj);
                wallInfo[tileset] = wi;
            }
            f.WallOk = wi.ok; f.Hp = wi.hp; f.Red = wi.red; f.Object = wi.obj;
            if (wi.ok)
            {
                if (!explosiveRisk.TryGetValue(wi.obj, out bool isRisk))
                {
                    isRisk = !string.IsNullOrEmpty(AIWallData.RiskText(server, wi.obj));
                    explosiveRisk[wi.obj] = isRisk;
                }
                f.Explosive = isRisk;
            }
        }

        private void PopulateRootFact(ref TileFact f, int tileset)
        {
            f.Break = PathBreak.RootTile;
            f.Tileset = tileset;
            if (tileset == AIMapWhy.UnknownTileset) return;
            if (!rootInfo.TryGetValue(tileset, out var ri))
            {
                bool ok = AIWallData.TryGetTile(server, TileType.bigRoot, tileset, out int hp, out int red, out ObjectID obj);
                ri = (ok, hp, red, obj);
                rootInfo[tileset] = ri;
            }
            f.WallOk = ri.ok; f.Hp = ri.hp; f.Red = ri.red; f.Object = ri.obj;
        }

        // Builds an immutable TileFact. In-view tiles read live tile layers; out-of-view tiles read only AITravel memory and static prefab data.
        // During validation, out-of-view tiles reuse the original observed memory fields so concurrent map growth does not cause false invalidation.
        internal bool HasNavWater { get; private set; }
        private void ReadWater(ref TileFact f, int2 t)
        {
            HasNavWater = true;
            f.NavWater = true;
            f.SeaWater = FillCaps.IsSeaWater?.Invoke(t.x, t.y) == true;
            f.HasOwnBoatAt = FillCaps.HasOwnBoatAt?.Invoke(t.x, t.y) == true;
        }

        private TileFact ReadFact(int2 t, HashSet<int2> blocked, HashSet<int2> occupied, TileFact? validated = null)
        {
            var f = new TileFact { Cost = -1 };
            f.Seen = AIVision.CanSee(Position, t);
            if (f.Seen)
            {
                f.Mapped = AITravel.MapUnknown;
                f.Known = true;
                if (tr == null) tr = new AITileReader(server);
                tr.Read(t, out var cell);
                if (cell.HasWall)
                {
                    PopulateWallFact(ref f, cell.Wall.tileset);
                    f.Immune = cell.HasImmune;
                    return f;
                }
                f.Walkable = cell.Walkable;
                if (f.Walkable && cell.HasWater && !cell.HasBridge) { f.Walkable = false; f.WaterOverGround = true; return f; }
                if (!f.Walkable)
                {
                    if (cell.HasRoot)
                        PopulateRootFact(ref f, cell.Root.tileset);
                    else if ((blocked != null && blocked.Contains(t)) || (occupied != null && occupied.Contains(t)))
                    {
                        f.Blocked = true;
                        f.Fill = FillKind.None;
                    }
                    else if (FillCaps != null)
                    {
                        var top = cell.Top;
                        f.Fill = AIFillCross.KindOf(top.tileType == TileType.water, top.tileset, top.tileType == TileType.pit);
                        if (f.Fill == FillKind.Water && !cell.HasBridge) ReadWater(ref f, t);
                        if (AIFillCross.Fillable(FillCaps, f.Fill, t.x, t.y)) { f.Break = PathBreak.Fill; f.Tileset = top.tileset; f.Cost = AIFillCross.FillCost; }
                    }
                    return f;
                }
                f.DamageFloor = cell.HasDamageFloor;
                f.WalkDoor = AIEdge.PassDoorTile(t);
                f.Blocked = blocked.Contains(t);
                if (f.WalkDoor)
                {
                    f.DoorThere = f.Blocked && AIEdge.DoorAt(server, t, Position) != null;
                    f.Cost = AIWayRules.DoorCost(true, f.Blocked, f.DoorThere);
                    if (!breachFloor && f.DamageFloor && f.Cost > 0 && f.Cost < AIWayRules.DamageFloorStepCost)
                        f.Cost = AIWayRules.DamageFloorStepCost;
                }
                else if (!f.Blocked) f.Cost = (!breachFloor && f.DamageFloor) ? AIWayRules.DamageFloorStepCost : 1;
                else if (breakables != null && breakables.TryGetValue(t, out var b))
                {
                    f.Break = PathBreak.Object; f.WallOk = true; f.Hp = b.hp; f.Red = b.red; f.Object = b.id; f.BreakIndex = b.e.Index; f.BreakVersion = b.e.Version; f.BreakSpan = b.span;
                }
                return f;
            }
            byte mapped, why, tileset;
            bool waterOverGround;
            if (validated.HasValue)
            {
                var orig = validated.Value;
                mapped = orig.Mapped;
                why = orig.MapWhy;
                tileset = AIMapWhy.HasTileset(why) ? (byte)orig.Tileset : AIMapWhy.UnknownTileset;
                waterOverGround = orig.WaterOverGround;
            }
            else if (AITravel.TryGetObservedTile(t, out var obs))
            {
                mapped = obs.State;
                why = obs.Why;
                tileset = obs.Tileset;
                waterOverGround = obs.WaterOverGround;
            }
            else
            {
                mapped = AITravel.MapUnknown;
                why = AIMapWhy.Unknown;
                tileset = AIMapWhy.UnknownTileset;
                waterOverGround = false;
            }
            f.Mapped = mapped;
            f.MapWhy = why;
            f.Known = AIWayRules.IsCellKnown(false, mapped);
            if (!f.Known) return f;
            if (waterOverGround)
            {
                f.Walkable = false;
                f.WaterOverGround = true;
                return f;
            }
            if (mapped != AITravel.MapWalk)
            {
                if (why == AIMapWhy.Wall || why == AIMapWhy.ImmuneWall)
                {
                    PopulateWallFact(ref f, tileset);
                    f.Immune = why == AIMapWhy.ImmuneWall;
                    return f;
                }
                if (why == AIMapWhy.Root)
                {
                    PopulateRootFact(ref f, tileset);
                    return f;
                }
                if (AIMapWhy.IsWater(why) || why == AIMapWhy.Pit || why == AIMapWhy.Lava)
                {
                    f.Walkable = false;
                    if (FillCaps != null)
                    {
                        f.Fill = AIMapWhy.FillKindFromWhy(why);
                        if (f.Fill == FillKind.Water) ReadWater(ref f, t);
                        if (AIFillCross.Fillable(FillCaps, f.Fill, t.x, t.y))
                        {
                            f.Break = PathBreak.Fill;
                            f.Tileset = why == AIMapWhy.Lava ? AIMapWhy.LavaTileset : 0;
                            f.Cost = AIFillCross.FillCost;
                        }
                    }
                    return f;
                }
            }
            bool passDoor = AIEdge.PassDoorTile(t);
            bool ownDoor = passDoor && AIEdge.IsWalkDoorTile(t);
            if (passDoor && !ownDoor)
            {
                f.Walkable = true;
                f.WalkDoor = true;
                f.DamageFloor = validated.HasValue ? validated.Value.DamageFloor : AITravel.KnownDamageFloor(t);
                f.Cost = AIWayRules.DoorCost(false, false, false);
                if (!breachFloor && f.DamageFloor && f.Cost > 0 && f.Cost < AIWayRules.DamageFloorStepCost)
                    f.Cost = AIWayRules.DamageFloorStepCost;
                return f;
            }
            if (mapped == AITravel.MapWalk)
            {
                f.Walkable = true;
                f.WalkDoor = passDoor;
                f.DamageFloor = validated.HasValue ? validated.Value.DamageFloor : AITravel.KnownDamageFloor(t);
                int baseCost = AIWayRules.WalkSurfaceCost(false, passDoor, false, false);
                f.Cost = (!breachFloor && f.DamageFloor && baseCost > 0 && baseCost < AIWayRules.DamageFloorStepCost)
                    ? AIWayRules.DamageFloorStepCost
                    : baseCost;
                return f;
            }
            if (why == AIMapWhy.Other) { f.Walkable = false; return f; }
            f.Walkable = true;
            return f;
        }

        // Can be restarted by the build owner before publishing an already completed plan. Changed is sticky;
        // the owner cancels the build instead of treating this as a proved unreachable target.
        public void BeginValidation()
        {
            if (pendingJobs != 0) throw new InvalidOperationException("Finish batch plans before validation.");
            validationStarted = true;
            validationPhase = 0;
            int fc = FrameClock != null ? FrameClock() : -1;
            if (fc >= 0 && fc == capturedFrame && AITravel.MapRev == capturedMapRev)
                validationIndex = validatedCount;
            else
            {
                validatedCount = 0;
                validationIndex = 0;
            }
            ValidationCompleted = Changed;
            LastStepWork = 0;
        }

        private void MarkChanged(string detail)
        {
            Changed = true; ValidationCompleted = true;
            Reason = "경로 계산 중 관측 상태 변경: " + detail;
        }

        public bool StepValidation(int workBudget)
        {
            LastStepWork = 0;
            if (ValidationCompleted || workBudget <= 0) return ValidationCompleted;
            if (!Ready || pendingJobs != 0) return false;
            tr = null;
            int budget = Math.Min(32, workBudget);
            while (!ValidationCompleted && LastStepWork < budget)
            {
                LastStepWork++;
                switch (validationPhase)
                {
                    case 0:
                        if ((checkMovement && !math.all(AIBody.Pos(server, player) == Position)) ||
                            FillCaps?.RidingBoat != true && !math.all(AIEdge.StandTile(server, Position) == Start) ||
                            (usesEdgePolicy && (AIEdge.AnyPlanActive != edgeActive || AIEdge.PlanMutationVer != edgeVer)))
                        { MarkChanged("위치 또는 경계 조건"); break; }
                        int damage = PlannedDamage(server, player, out int effect, out string note);
                        int rootDamage = PlannedDamage(server, player, out _, out _, wall: false);
                        if (damage != Damage || effect != MiningEffect || note != DamageNote || rootDamage != RootDamage || PlannedBreakDamage(server, player, rootDamage, out _) != BreakDamage)
                        { MarkChanged("계획 도구 피해"); break; }
                        validationPhase = 1;
                        break;
                    case 1:
                    case 2:
                        // 2026-11-08 user decision: moving objects/critters (blocked-object count or position) no longer
                        // cancel a finished preparation. The choices are sent; each chosen action plans its route again
                        // from the current objects when it starts. Terrain and edge changes below still apply.
                        validationPhase = 3;
                        break;
                    case 3:
                        if (validationIndex >= readTiles.Count) { validationPhase = 4; break; }
                        var t = readTiles[validationIndex++];
                        var original = tileFacts[t];
                        // Re-read in-view tiles live via tr.Read and revalidate out-of-view tiles from memory and edge/door state without tr.Read.
                        var current = ReadFact(t, objBlocked, objOccupied, original);
                        if (!original.Equals(current))
                        { MarkChanged("타일 (" + t.x + "," + t.y + ")"); break; }
                        if (edgeFacts.TryGetValue(t, out bool edge) &&
                            edge != (edgeActive && current.Wall && AIEdge.OpensEdge(t)))
                            MarkChanged("경계 타일 (" + t.x + "," + t.y + ")");
                        else if (rootEdgeFacts.TryGetValue(t, out bool protRoot) &&
                            protRoot != (edgeActive && current.Break == PathBreak.RootTile && AIEdge.IsProtectedRoot(t)))
                            MarkChanged("경계 뿌리 (" + t.x + "," + t.y + ")");
                        break;
                    case 4:
                        // Recheck moving/tool inputs at the end as validation itself may span several frames.
                        if ((checkMovement && !math.all(AIBody.Pos(server, player) == Position)) ||
                            FillCaps?.RidingBoat != true && !math.all(AIEdge.StandTile(server, Position) == Start) ||
                            (usesEdgePolicy && (AIEdge.AnyPlanActive != edgeActive || AIEdge.PlanMutationVer != edgeVer)))
                        { MarkChanged("검증 중 위치"); break; }
                        int finalDamage = PlannedDamage(server, player, out int finalEffect, out string finalNote);
                        int finalRoot = PlannedDamage(server, player, out _, out _, wall: false);
                        if (finalDamage != Damage || finalEffect != MiningEffect || finalNote != DamageNote || finalRoot != RootDamage || PlannedBreakDamage(server, player, finalRoot, out _) != BreakDamage)
                        { MarkChanged("검증 중 계획 도구 피해"); break; }
                        int fc = FrameClock != null ? FrameClock() : -1;
                        if (fc >= 0 && fc == capturedFrame && AITravel.MapRev == capturedMapRev) validatedCount = readTiles.Count;
                        ValidationCompleted = true;
                        break;
                }
            }
            return ValidationCompleted;
        }

    }

    // One pair per effective damage. Production plans all use the batch's captured damage; TEST ONLY
    // damage overrides retain their distinct costs without restarting either tree for each target.
    internal sealed class SharedTrees
    {
        private readonly PlanBatch batch;
        private readonly int damage;
        private readonly bool allowEdge;
        internal IEnumerable<int2> AskedTiles => costs.Keys;
        private readonly Dictionary<int2, int> costs;   // alloc1 A7: the batch's pooled table for its first damage (read by key)
        private AITunnelSearch.SharedSearchJob closed, open;
        public int Unknown { get; private set; }
        public int UnknownWalls { get; private set; }
        public int ImmuneWalls { get; private set; }
        public int ToolShortCount { get; private set; }
        public int ToolShortRed { get; private set; }
        public ObjectID ToolShortExample { get; private set; }

        internal SharedTrees(PlanBatch batch, int damage, bool allowEdge = false) { this.batch = batch; this.damage = damage; this.allowEdge = allowEdge; costs = batch.TakeCosts(); }
        // alloc1 A7: the batch is released — the trees' parts back to their pool
        internal void Release() { closed?.Release(); open?.Release(); }

        public AITunnelSearch.SharedSearchJob Tree(bool allowEdge)
        {
            // With no active edge policy both modes are exactly the same graph.
            bool openMode = allowEdge || !batch.edgeActive;
            var tree = openMode ? open : closed;
            if (tree != null) return tree;
            tree = new AITunnelSearch.SharedSearchJob((batch.Start.x, batch.Start.y),
                batch.WinLo, batch.WinHi, Cost,   // 모드성능 S4: the decision window (was the whole known map)
                openMode ? (Func<int, int, bool>)null : OpensEdge, AITunnelSearch.GuardMax, batch.Pooled);   // alloc1 A7
            if (openMode) open = tree; else closed = tree;
            batch.CountSearch();
            return tree;
        }

        public bool Step(AITunnelSearch.SharedSearchJob tree, int workBudget) => batch.StepTree(tree, workBudget);
        private bool OpensEdge(int x, int y) => batch.OpensEdge(new int2(x, y));
        public int Hits(int x, int y)
        {
            return batch.TryFact(new int2(x, y), out var f) ? batch.HitsOf(f, damage) : 0;
        }
        private int Cost(int x, int y)
        {
            var t = new int2(x, y);
            if (costs.TryGetValue(t, out int value)) return value;
            var f = batch.Fact(t);
            if (!allowEdge && batch.IsProtectedRoot(t, f))
            {
                costs.Add(t, -1);
                return -1;
            }
            value = batch.CostOf(f, damage);   // AIPathBreak: walls and breakable obstacles (검수 작은 것 6·7: objects by the weapon, shared by their tiles)
            if (value >= 0) value += batch.AvoidPenalty(x, y);
            costs.Add(t, value);
            if (!f.Known) Unknown++;
            else if (f.Immune) ImmuneWalls++;
            else if ((f.Wall && !f.WallOk) || (f.Break == PathBreak.RootTile && f.Tileset == AIMapWhy.UnknownTileset)) UnknownWalls++;
            else if (f.Wall && value < 0)
            {
                ToolShortCount++;
                if (ToolShortExample == ObjectID.None) ToolShortExample = f.Object;
                ToolShortRed = ToolShortRed == 0 ? f.Red : math.min(ToolShortRed, f.Red);
            }
            return value;
        }
    }

    // mergesearch: one input group of a batch's single searches — its closed (edge walls closed) and open expansions from
    // the batch start, with PlanJob.Cost's cost and facts. An expansion an exception broke is replaced by a new one.
    internal sealed class MergeGroup
    {
        private readonly PlanBatch batch;
        private readonly int damage;
        private readonly bool walkOnly, noExplosive, allowEdge;
        internal bool noFill;   // crossfill X2 (M3): the fill tiles closed (3-3)
        private readonly Dictionary<ObjectID, bool> explosiveObj = new Dictionary<ObjectID, bool>();
        private AITunnelMerge.Expansion closed, open;
        private long retired;   // expansions made by replaced (broken) expansions
        public long Expanded => retired + (closed?.Expanded ?? 0) + (open?.Expanded ?? 0);
        public long AskedCells => (closed?.Asks ?? 0) + (open?.Asks ?? 0);   // the cells the live expansions hold (memory)

        internal MergeGroup(PlanBatch batch, int damage, bool walkOnly, bool noExplosive, bool allowEdge = false)
        { this.batch = batch; this.damage = damage; this.walkOnly = walkOnly; this.noExplosive = noExplosive; this.allowEdge = allowEdge; }

        public AITunnelMerge.Expansion Get(bool closedMode)
        {
            var e = closedMode ? closed : open;
            if (e != null && !e.Broken) return e;
            if (e != null) retired += e.Expanded;
            e = new AITunnelMerge.Expansion((batch.Start.x, batch.Start.y), batch.WinLo, batch.WinHi,   // 모드성능 S4: the window
                Cost, closedMode ? (Func<int, int, bool>)OpensEdge : null, pooled: batch.Pooled);   // alloc1 A2 (a broken one is left to the GC)
            if (closedMode) closed = e; else open = e;
            batch.MergeExpansions++;
            return e;
        }

        // alloc1 A2: the batch is released — the live expansions' parts back to the pool (the counts stay readable)
        internal void Release()
        {
            closed?.Release(); open?.Release();
        }

        private bool OpensEdge(int x, int y) => batch.OpensEdge(new int2(x, y));

        // PlanJob.Cost without its per-job sets: the cost, and what a first visit adds to the plan's facts
        private int Cost(int x, int y, out AITunnelMerge.AskFact fact)
        {
            fact = default;
            var t = new int2(x, y);
            var f = batch.Fact(t);
            if (walkOnly) { fact.Unknown = !f.Known; if (f.Solid || f.Cost < 0) return -1; return f.Cost + batch.AvoidPenalty(x, y); }
            if (!allowEdge && batch.IsProtectedRoot(t, f)) return -1;
            int cost = batch.CostOf(f, damage);
            if (noExplosive && f.Wall && cost >= 0 && ExplosiveObj(f.Object)) return -1;   // 폭발 벽 2차 C4: visited, no fact
            if (noFill && f.Break == PathBreak.Fill) return -1;   // crossfill X2 (3-3): the fill tiles closed — visited, no fact
            if (!f.Known) fact.Unknown = true;
            else if (f.Immune) fact.Immune = true;
            else if ((f.Wall || f.Break == PathBreak.RootTile) && f.Tileset == AIMapWhy.UnknownTileset) fact.Unknown = true;
            else if (f.Wall && cost < 0)
            {
                fact.ToolShort = true; fact.Example = (int)f.Object; fact.ExampleIsNone = f.Object == ObjectID.None;
                fact.RedOk = f.WallOk; fact.Red = f.Red;
            }
            if (cost >= 0) cost += batch.AvoidPenalty(x, y);
            return cost;
        }

        private bool ExplosiveObj(ObjectID obj)
        {
            if (obj == ObjectID.None) return false;
            if (!explosiveObj.TryGetValue(obj, out bool x)) { try { x = AIWallData.IsExplosive(batch.server, obj); } catch { x = false; } explosiveObj[obj] = x; }
            return x;
        }
    }
}
