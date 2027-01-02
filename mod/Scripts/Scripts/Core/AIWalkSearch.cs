// AIWalkSearch — the walk's tile searches over observed cells, run in slices (Step) until they have an answer. None has a cell cap: a
// search ends with a path, or without one after every cell the walk can reach was looked at.
// - KnownPathSearch: goal-directed A* from one start (tile A* of AIWalkStep).
// - WalkPlanSearch: a list of tries, one after another, each round the avoid zones first and through them only when no way round exists;
//   the first try with a path is the answer. The slice given to Step is shared by the tries.
// - PathJoinSearch: the way from where the body stands now onto a path found from another tile.
// - ConnectedSearch: whether two cells are joined (both sides grow in turn, the smaller side ends the look).
// Unity-free (Tools/core-tests WalkSearchTests).
using System;
using System.Collections.Generic;
using Cell = AITravelRules.Cell;

/// <summary>A search that the shared path budget runs a slice at a time (AIBodyPlans).</summary>
public interface IWalkSearch
{
    bool Done { get; }
    /// <summary>Looks at up to `cells` more cells; true when it has its answer.</summary>
    bool Step(int cells);
    void Abandon();
}

public sealed class KnownPathSearch : IWalkSearch
{
    private const int ScratchKeepMax = 16384;
    private sealed class Scratch
    {
        public readonly Dictionary<Cell, Cell> Previous = new Dictionary<Cell, Cell>();
        public readonly Dictionary<Cell, int> G = new Dictionary<Cell, int>();
        public readonly List<(int f, int g, Cell c)> Heap = new List<(int f, int g, Cell c)>();
        public void Clear() { Previous.Clear(); G.Clear(); Heap.Clear(); }
    }
    [ThreadStatic] private static Scratch _free;

    private readonly Cell _start, _goal;
    private readonly IDictionary<Cell, bool> _observed;
    private readonly Func<Cell, bool> _allowed, _openToo;
    private readonly Func<Cell, Cell, bool> _edgeAllowed;
    private readonly Func<Cell, int> _stepCost;
    private readonly float _tolerance;
    private readonly Func<Cell, bool> _water;
    private readonly int _cut;
    private Scratch _sc;

    public bool Done { get; private set; }
    public List<Cell> Path { get; private set; }
    public int Dequeued { get; private set; }

    public KnownPathSearch(Cell start, Cell goal, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo, Func<Cell, Cell, bool> edgeAllowed = null, Func<Cell, int> stepCost = null, Func<Cell, bool> waterPassable = null)
    {
        _water = waterPassable;
        _start = start; _goal = goal; _observed = observed; _allowed = allowed; _tolerance = tolerance; _openToo = openToo; _edgeAllowed = edgeAllowed; _stepCost = stepCost;
        _cut = tolerance > 0f && !float.IsInfinity(tolerance) && !float.IsNaN(tolerance)
            ? (tolerance > int.MaxValue / 4 ? int.MaxValue / 2 : 2 * (int)Math.Ceiling(tolerance))
            : 0;
        if (!AITravelRules.HasReachableApproach(goal, tolerance, observed, allowed, openToo, _water)) { Done = true; return; }
        _sc = _free ?? new Scratch();
        _free = null;
        _sc.G[start] = 0;
        Push(_sc.Heap, (Heuristic(start), 0, start));
    }

    public bool Step(int cells)
    {
        if (Done) return true;
        try
        {
            var previous = _sc.Previous; var g = _sc.G; var heap = _sc.Heap;
            for (int left = cells; ; left--)
            {
                while (heap.Count != 0 && heap[0].g != g[heap[0].c]) Pop(heap);
                if (heap.Count == 0) { Done = true; return true; }
                if (left <= 0) return false;
                var e = Pop(heap);
                var at = e.c;
                Dequeued++;
                if (Reaches(at, _goal))
                {
                    var path = new List<Cell>();
                    while (!at.Equals(_start)) { path.Add(at); at = previous[at]; }
                    path.Reverse();
                    Path = path; Done = true; Release();
                    return true;
                }
                int minNg = e.g + 1;
                foreach (var d in AITravelRules.Directions)
                {
                    if (!Neighbour(at, d, out var n)) continue;
                    if (_edgeAllowed != null && !_edgeAllowed(at, n)) continue;
                    if (g.TryGetValue(n, out int og) && og <= minNg) continue;
                    if (_water != null ? !_water(n) : !_observed.TryGetValue(n, out bool no) || (!no && (_openToo == null || !_openToo(n)))) continue;
                    if (_allowed != null && !_allowed(n)) continue;
                    int ng = minNg;
                    if (_stepCost != null)
                    {
                        int step = _stepCost(n);
                        if (step < 1) step = 1;
                        ng = e.g + step;
                        if (g.TryGetValue(n, out int og2) && og2 <= ng) continue;
                    }
                    g[n] = ng; previous[n] = at; Push(heap, (ng + Heuristic(n), ng, n));
                }
            }
        }
        catch { Done = true; Release(); throw; }
    }

    /// <summary>After a search that ended without a path: whether a cell it reached would do for another goal.</summary>
    public bool ReachedFor(Cell goal)
    {
        if (_sc == null || !Done) return false;
        if (float.IsNaN(_tolerance) || float.IsInfinity(_tolerance)) return true;
        int r = _tolerance > 0f ? (int)Math.Floor(_tolerance) : 0;
        for (long dy = -r; dy <= r; dy++)
            for (long dx = -r; dx <= r; dx++)
            {
                long x = goal.X + dx, y = goal.Y + dy;
                if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue) continue;
                var c = new Cell((int)x, (int)y);
                if (_sc.G.ContainsKey(c) && Reaches(c, goal)) return true;
            }
        return false;
    }

    public void Abandon() { Done = true; Release(); }

    private bool Reaches(Cell at, Cell goal)
        => AITravelRules.Approach(at, goal, _tolerance, _observed, _allowed, _water)
           || (_water == null && _openToo != null && at.Equals(goal) && _observed.TryGetValue(at, out bool open) && (open || _openToo(at)) && (_allowed == null || _allowed(at)));

    private void Release()
    {
        var sc = _sc; _sc = null;
        if (sc == null) return;
        bool keep = sc.G.Count <= ScratchKeepMax && sc.Heap.Capacity <= ScratchKeepMax;
        sc.Clear();
        if (keep && _free == null) _free = sc;
    }

    internal static bool Neighbour(Cell at, Cell d, out Cell n)
    {
        n = default;
        if ((d.X > 0 && at.X == int.MaxValue) || (d.X < 0 && at.X == int.MinValue) ||
            (d.Y > 0 && at.Y == int.MaxValue) || (d.Y < 0 && at.Y == int.MinValue)) return false;
        n = new Cell(at.X + d.X, at.Y + d.Y);
        return true;
    }

    private int Heuristic(Cell c)
        => Math.Max(0, (int)Math.Min(int.MaxValue / 4, Math.Abs((long)c.X - _goal.X) + Math.Abs((long)c.Y - _goal.Y)) - _cut);
    private static bool Less((int f, int g, Cell c) a, (int f, int g, Cell c) b) => a.f != b.f ? a.f < b.f : a.g > b.g;
    private static void Push(List<(int f, int g, Cell c)> heap, (int f, int g, Cell c) e)
    {
        heap.Add(e); int i = heap.Count - 1;
        while (i > 0) { int p = (i - 1) / 2; if (!Less(heap[i], heap[p])) break; var t = heap[i]; heap[i] = heap[p]; heap[p] = t; i = p; }
    }
    private static (int f, int g, Cell c) Pop(List<(int f, int g, Cell c)> heap)
    {
        var top = heap[0]; var last = heap[heap.Count - 1]; heap.RemoveAt(heap.Count - 1);
        if (heap.Count > 0)
        {
            heap[0] = last; int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < heap.Count && Less(heap[l], heap[m])) m = l;
                if (r < heap.Count && Less(heap[r], heap[m])) m = r;
                if (m == i) break;
                var t = heap[i]; heap[i] = heap[m]; heap[m] = t; i = m;
            }
        }
        return top;
    }
}

/// <summary>One try of a WalkPlanSearch: from Start to within Tolerance of Goal.</summary>
public struct WalkTry
{
    public Cell Start, Goal;
    public IDictionary<Cell, bool> Observed;
    public Func<Cell, bool> Allowed, OpenToo, WaterPassable;
    public Func<Cell, Cell, bool> EdgeAllowed;
    public Func<Cell, int> StepCost;
    public float Tolerance;
    public (int x, int y, int r)[] AvoidZones;
}

public sealed class WalkPlanSearch : IWalkSearch
{
    private readonly IReadOnlyList<WalkTry> _tries;
    private KnownPathSearch _now, _through;   // _through: the search in hand has no zone left out (its reach is all the try can reach)
    private int _spent;

    public bool Done { get; private set; }
    public List<Cell> Path { get; private set; }
    /// <summary>The try that gave the path (-1: none did), and that try with the cells open to it when it did.</summary>
    public int Found { get; private set; } = -1;
    public WalkTry FoundTry { get; private set; }
    /// <summary>The path goes through avoid zones; without a path, the first try's answer to the same question.</summary>
    public bool UsedFallback { get; private set; }
    public int Dequeued => _spent + (_now?.Dequeued ?? 0);

    private int _at = -1;
    private Func<Cell, bool> _open;   // the cells open to the search in hand
    private bool _fallback, _firstFallback;
    private readonly List<KnownPathSearch> _ended = new List<KnownPathSearch>();

    public WalkPlanSearch(IReadOnlyList<WalkTry> tries) { _tries = tries; NextTry(); }
    public WalkPlanSearch(WalkTry one) : this(new[] { one }) { }

    public bool Step(int cells)
    {
        while (!Done)
        {
            int before = _now.Dequeued;
            if (!_now.Step(cells)) return false;
            cells -= _now.Dequeued - before;
            if (_now.Path != null)
            {
                Path = _now.Path; Found = _at; UsedFallback = _fallback;
                var t = _tries[_at]; t.Allowed = _open; FoundTry = t;
                End();
                return true;
            }
            _spent += _now.Dequeued;
            if (!ReferenceEquals(_now, _through)) { _now.Abandon(); _now = null; Through(); }
            else { _ended.Add(_now); _now = null; NextTry(); }
        }
        return true;
    }

    /// <summary>After it ended without a path: whether a cell the tries reached would do for another goal.</summary>
    public bool ReachedFor(Cell goal)
    {
        foreach (var s in _ended) if (s.ReachedFor(goal)) return true;
        return false;
    }

    public void Abandon() { End(); }

    private void NextTry()
    {
        if (_at == 0) _firstFallback = _fallback;
        if (++_at >= _tries.Count) { UsedFallback = _firstFallback; Done = true; return; }
        var t = _tries[_at];
        _fallback = false;
        var zones = t.AvoidZones;
        if (zones != null && zones.Length > 0 && AITravelRules.HasReachableApproach(t.Goal, t.Tolerance, t.Observed, t.Allowed, t.OpenToo, t.WaterPassable))
        {
            Func<Cell, bool> round = n => (t.Allowed == null || t.Allowed(n)) && !AITravelRules.AvoidTileBlocked(zones, n.X, n.Y, t.Start.X, t.Start.Y);
            _open = round;
            _now = new KnownPathSearch(t.Start, t.Goal, t.Observed, round, t.Tolerance, t.OpenToo, t.EdgeAllowed, t.StepCost, t.WaterPassable);
            _through = null;
            return;
        }
        Search(t);
    }

    private void Through() { _fallback = true; Search(_tries[_at]); }
    private void Search(WalkTry t) { _open = t.Allowed; _now = _through = new KnownPathSearch(t.Start, t.Goal, t.Observed, t.Allowed, t.Tolerance, t.OpenToo, t.EdgeAllowed, t.StepCost, t.WaterPassable); }

    private void End()
    {
        Done = true;
        if (_now != null) { _spent += _now.Dequeued; _now.Abandon(); _now = null; }
        _through = null;
        foreach (var s in _ended) s.Abandon();
        _ended.Clear();
    }
}

public sealed class PathJoinSearch : IWalkSearch
{
    private readonly List<Cell> _way;   // the start the path was found from, then the path
    private readonly Dictionary<Cell, int> _onWay = new Dictionary<Cell, int>();
    private readonly WalkTry _t;
    private readonly Queue<Cell> _queue;
    private readonly Dictionary<Cell, Cell> _previous = new Dictionary<Cell, Cell>();
    private readonly Dictionary<Cell, int> _g;
    private readonly List<(int g, Cell c)> _heap;
    private readonly Cell _from;

    public bool Done { get; private set; }
    /// <summary>From the body's cell (not in the list) to the path's end; null: the body cannot get onto the path.</summary>
    public List<Cell> Path { get; private set; }

    /// <param name="found">the try whose path is joined (WalkPlanSearch.FoundTry)</param>
    public PathJoinSearch(Cell from, in WalkTry found, IList<Cell> path)
    {
        _from = from; _t = found;
        _way = new List<Cell>(path.Count + 1) { found.Start };
        _way.AddRange(path);
        for (int i = 0; i < _way.Count; i++) _onWay[_way[i]] = i;
        _previous[from] = from;
        if (_t.StepCost != null)
        {
            _g = new Dictionary<Cell, int> { [from] = 0 };
            _heap = new List<(int g, Cell c)> { (0, from) };
        }
        else
        {
            _queue = new Queue<Cell>();
            _queue.Enqueue(from);
        }
    }

    private bool CanStepTo(Cell at, Cell n)
    {
        if (_t.EdgeAllowed != null && !_t.EdgeAllowed(at, n)) return false;
        if (!n.Equals(_t.Start))
        {
            if (_t.WaterPassable != null ? !_t.WaterPassable(n) : !_t.Observed.TryGetValue(n, out bool open) || (!open && (_t.OpenToo == null || !_t.OpenToo(n)))) return false;
            if (_t.Allowed != null && !_t.Allowed(n)) return false;
        }
        return true;
    }

    private void FinishJoin(Cell at, int wayIndex)
    {
        var l = new List<Cell>();
        for (var c = at; !c.Equals(_from); c = _previous[c]) l.Add(c);
        l.Reverse();
        l.AddRange(_way.GetRange(wayIndex + 1, _way.Count - wayIndex - 1));
        Path = l;
        Done = true;
    }

    public bool Step(int cells)
    {
        if (_t.StepCost != null)
        {
            for (; !Done; cells--)
            {
                while (_heap.Count != 0 && _heap[0].g != _g[_heap[0].c]) Pop(_heap);
                if (_heap.Count == 0) { Done = true; break; }
                if (cells <= 0) return false;
                var e = Pop(_heap);
                var at = e.c;
                if (_onWay.TryGetValue(at, out int i)) { FinishJoin(at, i); break; }
                foreach (var d in AITravelRules.Directions)
                {
                    if (!KnownPathSearch.Neighbour(at, d, out var n)) continue;
                    if (_g.TryGetValue(n, out int og0) && og0 <= e.g + 1) continue;
                    if (!CanStepTo(at, n)) continue;
                    int step = _t.StepCost(n);
                    if (step < 1) step = 1;
                    int ng = e.g + step;
                    if (_g.TryGetValue(n, out int og) && og <= ng) continue;
                    _g[n] = ng; _previous[n] = at; Push(_heap, (ng, n));
                }
            }
            return true;
        }
        for (; !Done; cells--)
        {
            if (_queue.Count == 0) { Done = true; break; }
            if (cells <= 0) return false;
            var at = _queue.Dequeue();
            if (_onWay.TryGetValue(at, out int i)) { FinishJoin(at, i); break; }
            foreach (var d in AITravelRules.Directions)
            {
                if (!KnownPathSearch.Neighbour(at, d, out var n) || _previous.ContainsKey(n)) continue;
                if (!CanStepTo(at, n)) continue;
                _previous[n] = at; _queue.Enqueue(n);
            }
        }
        return true;
    }

    private static void Push(List<(int g, Cell c)> heap, (int g, Cell c) e)
    {
        heap.Add(e); int i = heap.Count - 1;
        while (i > 0) { int p = (i - 1) / 2; if (heap[i].g >= heap[p].g) break; var t = heap[i]; heap[i] = heap[p]; heap[p] = t; i = p; }
    }
    private static (int g, Cell c) Pop(List<(int g, Cell c)> heap)
    {
        var top = heap[0]; var last = heap[heap.Count - 1]; heap.RemoveAt(heap.Count - 1);
        if (heap.Count > 0)
        {
            heap[0] = last; int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < heap.Count && heap[l].g < heap[m].g) m = l;
                if (r < heap.Count && heap[r].g < heap[m].g) m = r;
                if (m == i) break;
                var t = heap[i]; heap[i] = heap[m]; heap[m] = t; i = m;
            }
        }
        return top;
    }

    public void Abandon() { Done = true; }
}

/// <summary>Whether a walk from one cell gets to another over open cells (the first itself is not asked). Each side grows by one cell in turn, so
/// a cell shut in a small pocket is told after a look at the pocket.</summary>
public sealed class ConnectedSearch : IWalkSearch
{
    private readonly Func<Cell, bool> _open;
    private readonly HashSet<Cell>[] _seen;
    private readonly Queue<Cell>[] _queue = { new Queue<Cell>(), new Queue<Cell>() };
    private int _side;

    public bool Done { get; private set; }
    public bool Joined { get; private set; }

    public ConnectedSearch(Cell from, Cell to, Func<Cell, bool> open)
    {
        _open = open;
        _seen = new[] { new HashSet<Cell> { from }, new HashSet<Cell> { to } };
        _queue[0].Enqueue(from); _queue[1].Enqueue(to);
        if (from.Equals(to)) End(true); else if (!open(to)) End(false);
    }

    public bool Step(int cells)
    {
        for (; !Done && cells > 0; cells--, _side = 1 - _side)
        {
            if (_queue[_side].Count == 0) { End(false); break; }
            var at = _queue[_side].Dequeue();
            foreach (var d in AITravelRules.Directions)
            {
                if (!KnownPathSearch.Neighbour(at, d, out var n)) continue;
                if (_seen[1 - _side].Contains(n)) { End(true); break; }
                if (_seen[_side].Contains(n) || !_open(n)) continue;
                _seen[_side].Add(n); _queue[_side].Enqueue(n);
            }
        }
        return Done;
    }

    public void Abandon() { End(false); }
    private void End(bool joined) { if (Done) return; Done = true; Joined = joined; foreach (var q in _queue) q.Clear(); foreach (var h in _seen) h.Clear(); }
}
