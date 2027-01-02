// AITunnelSearch (Core) — the route search of the dig plan (AITunnel.Plan) without Unity: a cheapest-cost search on tiles
// (4 directions, the same order and heap as before), and the two passes of 제작대-놓기 실게임반영 검수 E1: first with the
// walls that open the base edge closed, then — only when there is no way — with them open (the plan then says so with the
// edge sentences). Not a rule against the edge: a way by a door or around comes first, the edge way stays possible.
// Tools/core-tests PlaceGoalTests checks the door-or-edge choice on small maps.
using System;
using System.Collections.Generic;

public static class AITunnelSearch
{
    public enum PlanBlockKind : byte { None = 0, BaseEdge = 1, Explosive = 2, Other = 3, FillLimit = 4, SeaNeedsBoat = 5 }

    public const int DoorStepCost = 2;   // 실게임 D1: an own / my door tile on a dig route (the open / close time)
    // the pop cap of every route search (FindJob, the shared trees, AITunnelMerge's expansions): a search that reaches it is
    // "not found within the search", not "no way" (재검수 G3)
    public const int GuardMax = 120000;

    // E4 + D1: a remembered door tile (own edge door or my door). seen: in view now; blockedNow: an object blocks it in
    // view; doorThere: a door is seen on it. A door seen there (or the tile out of view: the memory) is a way through at
    // DoorStepCost; in view with another object on it and no door: blocked; in view and empty: an open tile (1).
    public static int DoorTileCost(bool seen, bool blockedNow, bool doorThere)
    {
        if (!seen || doorThere) return DoorStepCost;
        return blockedNow ? -1 : 1;
    }

    // Cheapest route from start to target within [lo, hi]; cost(x, y) < 0 = blocked. The path excludes the start and ends
    // at the target; null when none. capped (재검수 G3): the search stopped at its step cap (guardMax), not "no way".
    public static List<(int x, int y)> Find((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, int guardMax = GuardMax) =>
        Find(start, target, lo, hi, cost, out _, guardMax);
    public static List<(int x, int y)> Find((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, out bool capped, int guardMax = GuardMax)
    {
        var job = new FindJob(start, target, lo, hi, cost, guardMax);
        while (!job.Step(int.MaxValue)) { }
        capped = job.Capped;
        return job.Result;
    }

    // Pure, resumable Dijkstra search. A work unit is one heap pop (at most four cost calls), one path
    // backtrack, or one reversal swap. The pop cap and tie order are independent of the caller's budget.
    // Call on one thread with stable callbacks/data for the lifetime of the job. Results are final only
    // when IsCompleted; nonpositive budgets do nothing. Timing excludes time between Step calls.
    // A pooled job (main thread only) takes its tables from Scratch and gives them back at Release; after it they cannot be read.
    public sealed class FindJob
    {
        private static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
        private Dictionary<(int, int), int> _g;
        private Dictionary<(int, int), (int, int)> _came;
        private HashSet<(int, int)> _settled;
        private Heap _heap;
        private Scratch _sc;
        // The tables of one search. Closed and EdgeMemo are used by the FindAvoidingEdgeJob whose first search holds this scratch.
        internal sealed class Scratch
        {
            internal readonly Dictionary<(int, int), int> G = new Dictionary<(int, int), int>();
            internal readonly Dictionary<(int, int), (int, int)> Came = new Dictionary<(int, int), (int, int)>();
            internal readonly HashSet<(int, int)> Settled = new HashSet<(int, int)>();
            internal readonly Heap Heap = new Heap();
            internal readonly HashSet<(int, int)> Closed = new HashSet<(int, int)>();
            internal readonly Dictionary<(int, int), bool> EdgeMemo = new Dictionary<(int, int), bool>();
            internal const int PoolMax = 8, KeepMaxTiles = 1 << 14;
            static readonly Stack<Scratch> _pool = new Stack<Scratch>();
            internal static int Pooled => _pool.Count;
            internal static Scratch Take() => _pool.Count > 0 ? _pool.Pop() : new Scratch();
            internal static void Give(Scratch s)
            {
                if (s.G.Count > KeepMaxTiles || s.EdgeMemo.Count > KeepMaxTiles || _pool.Count >= PoolMax || _pool.Contains(s)) return;
                s.G.Clear(); s.Came.Clear(); s.Settled.Clear(); s.Heap.Clear(); s.Closed.Clear(); s.EdgeMemo.Clear();
                _pool.Push(s);
            }
            internal static void ClearPool() => _pool.Clear();
        }
        /// <summary>A pooled job's tables back to the pool, once; Result, Capped and the times stay.</summary>
        public void Release()
        {
            var sc = _sc; if (sc == null) return;
            _sc = null; _g = null; _came = null; _settled = null; _heap = null;
            Scratch.Give(sc);
        }
        private readonly (int x, int y) _start, _target, _lo, _hi;
        private readonly Func<int, int, int> _cost;
        private readonly int _guardMax;
        private int _guard, _phase, _reverseIndex;
        private (int x, int y) _trace;
        private List<(int x, int y)> _path;
        private long _elapsedTicks;
        public bool IsCompleted => _phase == 3;
        public List<(int x, int y)> Result { get; private set; }
        public bool Capped { get; private set; }
        public int LastStepWork { get; private set; }
        public double ElapsedMilliseconds => _elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        // 모드성능 S4 (AIWindowLeg): a search that ran out without the target (no cap) — every reached tile's distance is final
        public bool TryDistance(int x, int y, out long g)
        {
            g = 0;
            if (!IsCompleted || Capped || Result != null || !_g.TryGetValue((x, y), out int v)) return false;
            g = v; return true;
        }
        // Returns the final distance for any tile popped and settled by a completed non-capped search (including succeeded searches).
        public bool TrySettledDistance(int x, int y, out long g)
        {
            g = 0;
            if (!IsCompleted || Capped || !_settled.Contains((x, y)) || !_g.TryGetValue((x, y), out int v)) return false;
            g = v; return true;
        }
        public (int x, int y) ParentOf((int x, int y) t) => _came[t];

        public FindJob((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, int guardMax = GuardMax, bool pooled = false)
            : this(start, target, lo, hi, cost, guardMax, pooled ? Scratch.Take() : null) { }

        internal FindJob((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, int guardMax, Scratch scratch)
        {
            _start = start; _target = target; _lo = lo; _hi = hi; _cost = cost; _guardMax = guardMax;
            _sc = scratch;
            _g = scratch?.G ?? new Dictionary<(int, int), int>(); _came = scratch?.Came ?? new Dictionary<(int, int), (int, int)>();
            _settled = scratch?.Settled ?? new HashSet<(int, int)>(); _heap = scratch?.Heap ?? new Heap();
            _g[start] = 0;
            _heap.Push(0, start);
        }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || workBudget <= 0) return IsCompleted;
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (!IsCompleted && LastStepWork < workBudget)
                {
                    LastStepWork++;
                    if (_phase == 1)
                    {
                        if (_trace != _start) { _path.Add(_trace); _trace = _came[_trace]; }
                        else _phase = 2;
                        continue;
                    }
                    if (_phase == 2)
                    {
                        int other = _path.Count - 1 - _reverseIndex;
                        if (_reverseIndex < other)
                        {
                            var tile = _path[_reverseIndex]; _path[_reverseIndex++] = _path[other]; _path[other] = tile;
                        }
                        else { Result = _path; _phase = 3; }
                        continue;
                    }
                    if (_heap.Count == 0) { _phase = 3; continue; }
                    if (_guard++ >= _guardMax) { Capped = true; _phase = 3; continue; }
                    var (f, c) = _heap.Pop();
                    if (_g.TryGetValue(c, out int cc) && f > cc) continue;
                    _settled.Add(c);
                    if (c == _target) { _path = new List<(int x, int y)>(); _trace = _target; _phase = 1; continue; }
                    for (int d = 0; d < 4; d++)
                    {
                        long nx = (long)c.Item1 + Dx[d], ny = (long)c.Item2 + Dy[d];
                        if (nx < int.MinValue || nx > int.MaxValue || ny < int.MinValue || ny > int.MaxValue) continue;
                        var n = ((int)nx, (int)ny);
                        if (n.Item1 < _lo.x || n.Item2 < _lo.y || n.Item1 > _hi.x || n.Item2 > _hi.y) continue;
                        int k = _cost(n.Item1, n.Item2);
                        if (k < 0) continue;
                        int ng = f + k;
                        if (_g.TryGetValue(n, out int og) && og <= ng) continue;
                        _g[n] = ng;
                        _came[n] = c;
                        _heap.Push(ng, n);
                    }
                }
            }
            finally { _elapsedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - began; }
            return IsCompleted;
        }
    }

    // Two-pass route search: pass 1 closes walls that open the base edge; pass 2 opens them only when pass 1 finds no way.
    public static List<(int x, int y)> FindAvoidingEdge((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, Func<int, int, bool> opensEdge, out bool usedEdge, out int edgeClosed, int guardMax = GuardMax)
    {
        var job = new FindAvoidingEdgeJob(start, target, lo, hi, cost, opensEdge, guardMax);
        while (!job.Step(int.MaxValue)) { }
        usedEdge = job.UsedEdge; edgeClosed = job.EdgeClosed;
        return job.Result;
    }

    public static int Hits(List<(int x, int y)> route, Func<int, int, int> hitsOf, bool skipLast = false)
    {
        int h = 0;
        if (route != null && hitsOf != null) for (int i = 0; i < route.Count - (skipLast ? 1 : 0); i++) h += Math.Max(0, hitsOf(route[i].x, route[i].y));
        return h;
    }

    // Resumable two-pass search avoiding base-edge walls first, falling back to an open search only when no closed path exists.
    public sealed class FindAvoidingEdgeJob
    {
        private readonly (int x, int y) _start, _target, _lo, _hi;
        private readonly Func<int, int, int> _cost;
        private readonly Func<int, int, bool> _opensEdge;
        private readonly int _guardMax;
        private readonly bool _strictEdge, _pooled;
        private HashSet<(int, int)> _closed;
        private Dictionary<(int, int), bool> _edgeMemo;
        private int _closedAtRelease;
        private readonly FindJob _firstJob;
        private FindJob _secondJob;
        private List<(int x, int y)> _first, _second;
        private int _phase;
        public bool IsCompleted => _phase == 4;
        public List<(int x, int y)> Result { get; private set; }
        public int LastStepWork { get; private set; }
        public bool UsedEdge { get; private set; }
        public int EdgeClosed => _closed?.Count ?? _closedAtRelease;
        public bool FirstCapped => _firstJob.Capped;
        public bool AllCapped { get; private set; }
        public int Passes { get; private set; } = 1;
        public double Ms1 => _firstJob.ElapsedMilliseconds;
        public double Ms2 => _secondJob == null ? 0 : _secondJob.ElapsedMilliseconds;
        public FindJob FirstSearch => _firstJob;
        public FindJob SecondSearch => _secondJob;

        public FindAvoidingEdgeJob((int x, int y) start, (int x, int y) target, (int x, int y) lo, (int x, int y) hi, Func<int, int, int> cost, Func<int, int, bool> opensEdge, int guardMax = GuardMax, bool strictEdge = false, bool pooled = false)
        {
            _start = start; _target = target; _lo = lo; _hi = hi; _cost = cost; _opensEdge = opensEdge;
            _guardMax = guardMax; _strictEdge = strictEdge; _pooled = pooled;
            var sc = pooled ? FindJob.Scratch.Take() : null;
            _closed = sc?.Closed ?? new HashSet<(int, int)>(); _edgeMemo = sc?.EdgeMemo ?? new Dictionary<(int, int), bool>();
            _firstJob = new FindJob(start, target, lo, hi, ClosedCost, guardMax, sc);
        }

        /// <summary>A pooled job's tables (both searches') back to the pool, once; the result, flags and counts stay.</summary>
        public void Release()
        {
            if (!_pooled || _closed == null) return;
            _closedAtRelease = _closed.Count; _closed = null; _edgeMemo = null;
            _secondJob?.Release(); _firstJob.Release();   // the first search's tables (Closed and EdgeMemo grown) on top for the next Take
        }

        private int ClosedCost(int x, int y)
        {
            int k = _cost(x, y);
            if (k >= 0 && (_strictEdge || (x, y) != _target))
            {
                if (!_edgeMemo.TryGetValue((x, y), out bool opens)) _edgeMemo[(x, y)] = opens = _opensEdge(x, y);
                if (opens) { _closed.Add((x, y)); return -1; }
            }
            return k;
        }

        private void StartSecond()
        {
            _secondJob = new FindJob(_start, _target, _lo, _hi, _cost, _guardMax, _pooled);
            Passes = 2; _phase = 2;
        }

        private void Finish(List<(int x, int y)> result) { Result = result; _phase = 4; }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            while (!IsCompleted && LastStepWork < workBudget)
            {
                if (_phase == 0 || _phase == 2)
                {
                    var search = _phase == 0 ? _firstJob : _secondJob;
                    search.Step(workBudget - LastStepWork);
                    LastStepWork += search.LastStepWork;
                    if (!search.IsCompleted) break;
                    if (_phase == 0) { _first = search.Result; _phase = 1; }
                    else { _second = search.Result; _phase = 3; }
                    continue;
                }
                LastStepWork++;
                if (_phase == 1)
                {
                    if (_first != null || _closed.Count == 0 || _strictEdge) { AllCapped = _first == null && FirstCapped; Finish(_first); }
                    else StartSecond();
                }
                else
                {
                    UsedEdge = _second != null;
                    AllCapped = _second == null && FirstCapped && _secondJob.Capped;
                    Finish(_second);
                }
            }
            return IsCompleted;
        }
    }
    // One finite, stable cost graph can serve every target. Closed edge tiles are never expanded:
    // a query may attach its own target as one final step, so it cannot open a passage for other targets.
    // Work is bounded by heap pops, independently of the number of queries. Cost/edge callbacks are
    // memoized, including blocked/unknown tiles. The start is seeded even if outside bounds or blocked,
    // matching FindJob. Distances use long so large nonnegative tile costs cannot wrap negative.
    public sealed class SharedSearchJob
    {
        private static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
        internal sealed class Tile
        {
            public bool CostKnown, Closed, Settled;
            public int Cost;
            public long Distance = long.MaxValue;
            public (int x, int y) Parent;
        }
        // 할당줄이기 alloc1 A7 (impl-5.md): a pooled tree (the decision preparation's batch) takes its tile table, closed set, heap
        // and Tile objects from Scratch and gives them back at Release (a reused Tile is set to a new one's values first).
        // Read by key only (the tables), so the same pops and answers as new ones; after Release the tree cannot be read.
        private Dictionary<(int, int), Tile> _tiles;
        private HashSet<(int, int)> _closed;
        private SharedHeap _heap;
        private Scratch _sc;
        private int _closedAtRelease;
        public bool Released { get; private set; }
        internal sealed class Scratch
        {
            internal readonly Dictionary<(int, int), Tile> Tiles = new Dictionary<(int, int), Tile>();
            internal readonly HashSet<(int, int)> Closed = new HashSet<(int, int)>();
            internal readonly SharedHeap Heap = new SharedHeap();
            internal readonly Stack<Tile> Free = new Stack<Tile>();
            internal const int PoolMax = 4, KeepMaxTiles = 1 << 15;
            static readonly Stack<Scratch> _pool = new Stack<Scratch>();
            static readonly object _lock = new object();
            internal static int Pooled { get { lock (_lock) return _pool.Count; } }
            internal static Scratch Take() { lock (_lock) { if (_pool.Count > 0) return _pool.Pop(); } return new Scratch(); }
            internal static void Give(Scratch s)
            {
                bool keep = s.Tiles.Count + s.Free.Count <= KeepMaxTiles;
                if (keep) foreach (var t in s.Tiles.Values) s.Free.Push(t);
                s.Tiles.Clear(); s.Closed.Clear(); s.Heap.Clear();
                if (!keep) return;
                lock (_lock) { if (_pool.Count < PoolMax && !_pool.Contains(s)) _pool.Push(s); }
            }
            internal static void ClearPool() { lock (_lock) _pool.Clear(); }
        }
        private Tile NewTile()
        {
            if (_sc == null || _sc.Free.Count == 0) return new Tile();
            var t = _sc.Free.Pop();
            t.CostKnown = false; t.Closed = false; t.Settled = false; t.Cost = 0; t.Distance = long.MaxValue; t.Parent = default;
            return t;
        }
        /// <summary>alloc1 A7: a pooled tree's parts back to the pool, once (its batch is done); its counts stay.</summary>
        public void Release()
        {
            var sc = _sc; if (sc == null) return;
            _sc = null; Released = true; _closedAtRelease = _closed.Count;
            _tiles = null; _closed = null; _heap = null;
            Scratch.Give(sc);
        }
        private readonly (int x, int y) _start, _lo, _hi;
        private readonly Func<int, int, int> _cost;
        private readonly Func<int, int, bool> _opensEdge;
        private readonly int _guardMax;
        private long _elapsedTicks, _frontierCost = long.MaxValue;
        public bool IsCompleted { get; private set; }
        public bool Capped { get; private set; }
        public int LastStepWork { get; private set; }
        public int HeapPops { get; private set; }
        public int ExpandedTiles { get; private set; }
        public int CostCalls { get; private set; }
        public int EdgeClosed => _closed?.Count ?? _closedAtRelease;
        public double ElapsedMilliseconds => _elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        // 모드성능 S4 (AIWindowLeg): a finished tree's settled distance (not after a cap)
        public bool TryDistance(int x, int y, out long g)
        {
            g = 0;
            if (!IsCompleted || Capped || !_tiles.TryGetValue((x, y), out var t) || !t.Settled) return false;
            g = t.Distance; return true;
        }

        public SharedSearchJob((int x, int y) start, (int x, int y) lo, (int x, int y) hi,
            Func<int, int, int> cost, Func<int, int, bool> opensEdge = null, int guardMax = GuardMax, bool pooled = false)
        {
            _start = start; _lo = lo; _hi = hi; _cost = cost; _opensEdge = opensEdge; _guardMax = guardMax;
            var sc = pooled ? Scratch.Take() : null;
            _sc = sc;
            _tiles = sc?.Tiles ?? new Dictionary<(int, int), Tile>(); _closed = sc?.Closed ?? new HashSet<(int, int)>(); _heap = sc?.Heap ?? new SharedHeap();
            var st = NewTile(); st.Distance = 0;
            _tiles[start] = st;
            _heap.Push(0, start);
        }

        private bool InBounds((int x, int y) tile) =>
            tile.x >= _lo.x && tile.y >= _lo.y && tile.x <= _hi.x && tile.y <= _hi.y;

        private Tile GetTile((int x, int y) position)
        {
            if (!_tiles.TryGetValue(position, out var tile)) _tiles[position] = tile = NewTile();
            if (!tile.CostKnown)
            {
                tile.Cost = _cost(position.x, position.y);
                CostCalls++;
                tile.Closed = tile.Cost >= 0 && _opensEdge != null && _opensEdge(position.x, position.y);
                tile.CostKnown = true;
            }
            return tile;
        }

        private static bool Neighbor((int x, int y) tile, int direction, out (int x, int y) neighbor)
        {
            long x = (long)tile.x + Dx[direction], y = (long)tile.y + Dy[direction];
            neighbor = default;
            if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue) return false;
            neighbor = ((int)x, (int)y);
            return true;
        }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || workBudget <= 0) return IsCompleted;
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (!IsCompleted && LastStepWork < workBudget)
                {
                    LastStepWork++;
                    if (_heap.Count == 0) { IsCompleted = true; continue; }
                    if (HeapPops >= _guardMax)
                    {
                        Capped = true; _frontierCost = _heap.MinimumCost; IsCompleted = true; continue;
                    }
                    var (distance, position) = _heap.Pop();
                    HeapPops++;
                    Tile current = _tiles[position];
                    if (current.Settled || distance != current.Distance) continue;
                    current.Settled = true;
                    ExpandedTiles++;
                    for (int direction = 0; direction < 4; direction++)
                    {
                        if (!Neighbor(position, direction, out var next) || !InBounds(next)) continue;
                        Tile tile = GetTile(next);
                        if (tile.Cost < 0) continue;
                        if (tile.Closed) { _closed.Add(next); continue; }
                        long candidate = distance + tile.Cost;
                        if (tile.Settled || candidate >= tile.Distance) continue;
                        tile.Distance = candidate; tile.Parent = position;
                        _heap.Push(candidate, next);
                    }
                }
            }
            finally { _elapsedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - began; }
            return IsCompleted;
        }

        public SharedQueryJob CreateQuery((int x, int y) target, Func<int, int, int> hitsOf = null)
        {
            if (!IsCompleted) throw new InvalidOperationException("Complete the shared search before querying paths.");
            return new SharedQueryJob(this, target, hitsOf);
        }

        // Only settled distances may be returned after a cap. For a terminal-only target, the
        // frontier lower bound must also prove that no unsettled neighbor can improve the route.
        internal bool Resolve((int x, int y) target, out (int x, int y) parent, out long cost, out bool capped)
        {
            parent = target; cost = -1; capped = Capped;
            if (target == _start)
            {
                if (!_tiles[_start].Settled) return false;
                cost = 0; capped = false; return true;
            }
            if (!InBounds(target)) { capped = false; return false; }
            Tile tile = GetTile(target);
            if (tile.Cost < 0) { capped = false; return false; }
            if (!tile.Closed)
            {
                if (!tile.Settled) return false;
                parent = tile.Parent; cost = tile.Distance; capped = false; return true;
            }
            long best = long.MaxValue;
            for (int direction = 0; direction < 4; direction++)
            {
                if (!Neighbor(target, direction, out var neighbor)) continue;
                if (!_tiles.TryGetValue(neighbor, out var adjacent) || !adjacent.Settled) continue;
                if (adjacent.Distance >= best) continue;
                best = adjacent.Distance; parent = neighbor;
            }
            if (best == long.MaxValue || (Capped && best > _frontierCost)) return false;
            cost = best + tile.Cost; capped = false; return true;
        }

        internal (int x, int y) Start => _start;
        internal (int x, int y) ParentOf((int x, int y) tile) => _tiles[tile].Parent;
        internal int ClosedExcept((int x, int y) target) => _closed.Count - (_closed.Contains(target) ? 1 : 0);
    }

    // Query work is O(path length) with no heap search. One work unit resolves at most four neighbors,
    // backtracks one tile (and its hits), or swaps one pair. Returned hits describe this actual path,
    // including when equal-cost tree ties select a different optimum from a target-specific search.
    public sealed class SharedQueryJob
    {
        private readonly SharedSearchJob _tree;
        private readonly (int x, int y) _target;
        private readonly Func<int, int, int> _hitsOf;
        private (int x, int y) _trace, _terminalParent;
        private List<(int x, int y)> _path;
        private int _phase, _reverseIndex;
        private long _elapsedTicks;
        public bool IsCompleted => _phase == 3;
        public List<(int x, int y)> Result { get; private set; }
        public bool Capped { get; private set; }
        public long TotalCost { get; private set; } = -1;
        public int Hits { get; private set; }
        public int IntermediateHits { get; private set; }
        public int EdgeClosed => _tree.ClosedExcept(_target);
        public int LastStepWork { get; private set; }
        public double ElapsedMilliseconds => _elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        internal SharedQueryJob(SharedSearchJob tree, (int x, int y) target, Func<int, int, int> hitsOf)
        { _tree = tree; _target = target; _hitsOf = hitsOf; }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || workBudget <= 0) return IsCompleted;
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (!IsCompleted && LastStepWork < workBudget)
                {
                    LastStepWork++;
                    if (_phase == 0)
                    {
                        bool found = _tree.Resolve(_target, out _terminalParent, out long cost, out bool capped);
                        Capped = capped; TotalCost = cost;
                        if (!found) { _phase = 3; continue; }
                        _path = new List<(int x, int y)>(); _trace = _target; _phase = 1;
                    }
                    else if (_phase == 1)
                    {
                        if (_trace == _tree.Start) { _phase = 2; continue; }
                        int hits = _hitsOf == null ? 0 : Math.Max(0, _hitsOf(_trace.x, _trace.y));
                        Hits += hits;
                        if (_path.Count > 0) IntermediateHits += hits;
                        _path.Add(_trace);
                        _trace = _path.Count == 1 ? _terminalParent : _tree.ParentOf(_trace);
                    }
                    else
                    {
                        int other = _path.Count - 1 - _reverseIndex;
                        if (_reverseIndex < other)
                        {
                            var tile = _path[_reverseIndex]; _path[_reverseIndex++] = _path[other]; _path[other] = tile;
                        }
                        else { Result = _path; _phase = 3; }
                    }
                }
            }
            finally { _elapsedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - began; }
            return IsCompleted;
        }
    }

    internal sealed class SharedHeap
    {
        private readonly List<(long cost, (int x, int y) tile)> _items = new List<(long, (int, int))>();
        public int Count => _items.Count;
        public void Clear() => _items.Clear();
        public long MinimumCost => _items[0].cost;
        public void Push(long cost, (int x, int y) tile)
        {
            _items.Add((cost, tile));
            int index = _items.Count - 1;
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (_items[parent].cost <= _items[index].cost) break;
                (_items[parent], _items[index]) = (_items[index], _items[parent]);
                index = parent;
            }
        }
        public (long cost, (int x, int y) tile) Pop()
        {
            var result = _items[0];
            var last = _items[_items.Count - 1];
            _items.RemoveAt(_items.Count - 1);
            if (_items.Count == 0) return result;
            _items[0] = last;
            int index = 0;
            while (true)
            {
                int left = 2 * index + 1, right = left + 1, smallest = index;
                if (left < _items.Count && _items[left].cost < _items[smallest].cost) smallest = left;
                if (right < _items.Count && _items[right].cost < _items[smallest].cost) smallest = right;
                if (smallest == index) return result;
                (_items[smallest], _items[index]) = (_items[index], _items[smallest]);
                index = smallest;
            }
        }
    }

    internal sealed class Heap
    {
        private readonly List<(int f, (int x, int y) p)> _a = new List<(int, (int, int))>();
        public int Count => _a.Count;
        public void Clear() => _a.Clear();
        public void Push(int f, (int x, int y) p)
        {
            _a.Add((f, p));
            int i = _a.Count - 1;
            while (i > 0) { int up = (i - 1) / 2; if (_a[up].f <= _a[i].f) break; (_a[up], _a[i]) = (_a[i], _a[up]); i = up; }
        }
        public (int f, (int x, int y) p) Pop()
        {
            var top = _a[0];
            var last = _a[_a.Count - 1];
            _a.RemoveAt(_a.Count - 1);
            if (_a.Count > 0)
            {
                _a[0] = last;
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, m = i;
                    if (l < _a.Count && _a[l].f < _a[m].f) m = l;
                    if (r < _a.Count && _a[r].f < _a[m].f) m = r;
                    if (m == i) break;
                    (_a[m], _a[i]) = (_a[i], _a[m]); i = m;
                }
            }
            return top;
        }
    }
}
