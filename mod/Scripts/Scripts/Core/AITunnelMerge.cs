// AITunnelMerge (Core) — same-start single searches of one preparation build share one continued expansion
// (mergesearch-20261113, stall-share.md (e′)). Results are those of the separate AITunnelSearch.FindWithDetourJob runs:
//
// - FindJob is Dijkstra without a heuristic: the target only decides when it stops. With the same start, costs and heap,
//   the pops before the target's pop are the same for every target. Expansion runs that pop order once and keeps it; a
//   target settled earlier is read back (its parent chain is final once popped), a later one continues the expansion.
// - A popped tile is expanded only when some query needs a later pop, so the tiles whose cost is asked are exactly the
//   union of what the separate searches ask (the lazy fact reads and the batch validation set stay the same).
// - The side facts of one search (unknown tiles, tool-short walls with the first example and the reduction fold, closed
//   edge walls) are folds over the tiles asked before the target's pop: each first ask keeps its pop stamp and the fold
//   state after it, so a target's facts are the fold at its prefix (pass 2 adds its own asks not asked in pass 1).
// - The one target-dependent cost: pass 1 never closes its own target (FindWithDetourJob.ClosedCost). A target that is a
//   closed edge wall (cost >= 0 and opensEdge) is a different graph there; its query says NeedsFallback and the caller
//   runs the separate search as before. The expansion stops after the pop that asked it, a pop that search also makes.
//
// Main thread / one thread; costs and edge answers must be stable for the expansion's lifetime (a batch's facts are).
// Tools/merge-search-tests runs the real AITunnel plans on synthetic maps, separate against merged and old against new.
using System;
using System.Collections.Generic;

public static class AITunnelMerge
{
    // What one first cost ask contributes to the plan's facts (AITunnel.PlanJob.Cost): an unknown tile, or a known wall
    // the tool cannot mine (its reduction when the wall data is known, and its object as the example).
    public struct AskFact
    {
        public bool Unknown, Immune, ToolShort, RedOk, ExampleIsNone;
        public int Red, Example;
    }
    public delegate int CostFn(int x, int y, out AskFact fact);

    // The plan's facts folded in ask order: the same steps PlanJob.Cost takes on a first visit, plus closed edge walls.
    public struct Fold
    {
        public int Unknown, Immune, ToolShort, Red, Example, Closed;
        public bool HasExample;
        public void Add(in AskFact f, bool closed)
        {
            if (closed) Closed++;
            if (f.Unknown) { Unknown++; return; }
            if (f.Immune) { Immune++; return; }
            if (!f.ToolShort) return;
            ToolShort++;
            if (!HasExample) { Example = f.Example; HasExample = !f.ExampleIsNone; }
            if (f.RedOk) Red = Red == 0 ? f.Red : Math.Min(Red, f.Red);
        }
    }

    // One continued FindJob from one start over one cost graph. Closed mode (opensEdge given): a tile with cost >= 0 that
    // opens the edge is never entered — for every tile, the target too (that target's query falls back).
    public sealed class Expansion
    {
        private static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };
        internal struct Rec
        {
            public int G, Cost, Ask, SettledAt, SettleOrd;
            public bool HasG, CostKnown, Closed;
            public (int x, int y) Tile, Came;
        }
        // 할당줄이기 alloc1 (2026-11-24, impl-5.md A2): the records, the index, the heap and the ask lists are one Scratch. A
        // pooled expansion (the decision preparation's batch) takes one from Scratch.Take and gives it back at Release
        // (cleared, capacity kept), so the next preparation does not grow them again. A scratch is held by one live expansion
        // at a time; after Release this expansion has none (a late read throws instead of seeing another search's tiles).
        // Same pops, asks and folds: Add writes a whole record before it is read; Dictionary lookups do not depend on the past.
        private Scratch _sc;
        private Rec[] _recs;
        private int _recCount;
        private Dictionary<(int, int), int> _index;
        private MinHeap _heap;
        private readonly (int x, int y) _start, _lo, _hi;
        private readonly CostFn _cost;
        private readonly Func<int, int, bool> _opensEdge;
        private readonly int _guardMax;
        private int _guard, _pendingRec = -1, _pendingPop;
        // first asks in order: tile, pop stamp, fact, and the fold after it
        private List<(int x, int y)> _askTile;
        private List<int> _askStamp;
        private List<AskFact> _askFact;
        private List<Fold> _askFold;
        private int _asksAtRelease;
        public bool Released { get; private set; }
        public bool Done { get; private set; }
        public bool Capped { get; private set; }
        public bool Broken { get; private set; }   // an exception left a pop half done: the owner makes a new expansion
        public bool ClosedMode => _opensEdge != null;
        public int Expanded { get; private set; }   // tiles whose neighbours were asked
        public int Pops => _guard;
        public int Asks => _askTile?.Count ?? _asksAtRelease;
        public (int x, int y) Start => _start;

        /// <summary>alloc1 A2: an expansion's growing parts, kept for the next expansion (main thread; a lock for safety).</summary>
        public sealed class Scratch
        {
            internal Rec[] Recs = new Rec[256];
            internal readonly Dictionary<(int, int), int> Index = new Dictionary<(int, int), int>();
            internal readonly MinHeap Heap = new MinHeap();
            internal readonly List<(int x, int y)> AskTile = new List<(int, int)>();
            internal readonly List<int> AskStamp = new List<int>();
            internal readonly List<AskFact> AskFact = new List<AskFact>();
            internal readonly List<Fold> AskFold = new List<Fold>();
            /// <summary>A scratch grown past this many records (a capped expansion) is not kept: the GC takes it as before.</summary>
            public const int KeepMaxRecs = 1 << 15;
            /// <summary>At most this many idle scratches (4 members' live preparations × closed and open).</summary>
            public const int PoolMax = 8;
            static readonly Stack<Scratch> _pool = new Stack<Scratch>();
            static readonly object _lock = new object();
            public static int Pooled { get { lock (_lock) return _pool.Count; } }
            public static long Taken, Reused;   // diagnostics (tests)
            internal static Scratch Take()
            {
                lock (_lock)
                {
                    Taken++;
                    if (_pool.Count > 0) { Reused++; return _pool.Pop(); }
                }
                return new Scratch();
            }
            internal static void Give(Scratch s, int recCount)
            {
                // the used records are cleared too: no tile, parent or cost of this search stays in the pool
                Array.Clear(s.Recs, 0, Math.Min(recCount, s.Recs.Length));
                s.Index.Clear(); s.Heap.Clear(); s.AskTile.Clear(); s.AskStamp.Clear(); s.AskFact.Clear(); s.AskFold.Clear();
                if (s.Recs.Length > KeepMaxRecs) return;
                lock (_lock) { if (_pool.Count < PoolMax && !_pool.Contains(s)) _pool.Push(s); }
            }
            public static void ClearPool() { lock (_lock) _pool.Clear(); }
        }

        public Expansion((int x, int y) start, (int x, int y) lo, (int x, int y) hi, CostFn cost, Func<int, int, bool> opensEdge, int guardMax = AITunnelSearch.GuardMax, bool pooled = false)
        {
            _start = start; _lo = lo; _hi = hi; _cost = cost; _opensEdge = opensEdge; _guardMax = guardMax;
            var sc = pooled ? Scratch.Take() : new Scratch();
            if (pooled) _sc = sc;
            _recs = sc.Recs; _index = sc.Index; _heap = sc.Heap;
            _askTile = sc.AskTile; _askStamp = sc.AskStamp; _askFact = sc.AskFact; _askFold = sc.AskFold;
            int r = Add(start);
            _recs[r].G = 0; _recs[r].HasG = true;
            _heap.Push(0, start);
        }

        private int Add((int x, int y) t)
        {
            if (_recCount == _recs.Length) { Array.Resize(ref _recs, _recs.Length * 2); if (_sc != null) _sc.Recs = _recs; }
            int r = _recCount++;
            _recs[r] = new Rec { Ask = -1, SettledAt = -1, SettleOrd = -1, Tile = t };
            _index.Add(t, r);
            return r;
        }

        /// <summary>alloc1 A2: a pooled expansion's scratch back to the pool, once, when its batch is done. After it the expansion
        /// cannot be read (its records are gone: a late read throws).</summary>
        public void Release()
        {
            var sc = _sc;
            if (sc == null) return;
            _sc = null; Released = true; Done = true;
            int n = _recCount;
            _asksAtRelease = _askTile.Count;
            _recs = null; _index = null; _heap = null; _askTile = null; _askStamp = null; _askFact = null; _askFold = null;
            Scratch.Give(sc, n);
        }

        // Settled (popped as current): its pop index and the expansions made before it. Its route is final.
        public bool Settled((int x, int y) t, out int popIndex, out int settleOrd)
        {
            popIndex = -1; settleOrd = -1;
            if (!_index.TryGetValue(t, out int r) || _recs[r].SettledAt < 0) return false;
            popIndex = _recs[r].SettledAt; settleOrd = _recs[r].SettleOrd;
            return true;
        }
        // asked and closed as an edge wall
        public bool AskedClosed((int x, int y) t) => _index.TryGetValue(t, out int r) && _recs[r].CostKnown && _recs[r].Closed;
        // the first-ask index of a tile, -1 when never asked
        public int AskIndex((int x, int y) t) => _index.TryGetValue(t, out int r) ? _recs[r].Ask : -1;
        public (int x, int y) AskTile(int i) => _askTile[i];
        public AskFact AskFactAt(int i) => _askFact[i];
        // the asks of a search that stopped at pop popIndex (stamps before it); all when it ran out (popIndex < 0)
        public int PrefixLength(int popIndex)
        {
            if (popIndex < 0) return _askTile.Count;
            int lo = 0, hi = _askStamp.Count;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (_askStamp[mid] < popIndex) lo = mid + 1; else hi = mid; }
            return lo;
        }
        public Fold FoldAt(int prefixLength) => prefixLength == 0 ? default : _askFold[prefixLength - 1];
        public (int x, int y) Parent((int x, int y) t) => _recs[_index[t]].Came;
        // 모드성능 S4 (AIWindowLeg): a run-out expansion's settled distance (not after a cap)
        public bool TryDistance(int x, int y, out long g)
        {
            g = 0;
            if (!Done || Capped || Broken || !_index.TryGetValue((x, y), out int r) || _recs[r].SettledAt < 0) return false;
            g = _recs[r].G; return true;
        }

        // One unit: the pending pop's expansion (the neighbours FindJob asks right after that pop), then the next pop.
        public void Step()
        {
            if (Done) return;
            try
            {
                if (_pendingRec >= 0) { int r = _pendingRec; _pendingRec = -1; Expand(r, _pendingPop); }
                if (_heap.Count == 0) { Done = true; return; }
                if (_guard++ >= _guardMax) { Capped = true; Done = true; return; }
                var (f, c) = _heap.Pop();
                int ci = _index[c];
                if (_recs[ci].HasG && f > _recs[ci].G) return;
                _recs[ci].SettledAt = _guard - 1; _recs[ci].SettleOrd = Expanded;
                _pendingRec = ci; _pendingPop = _guard - 1;
            }
            catch { Broken = true; Done = true; throw; }
        }

        private void Expand(int ci, int pop)
        {
            Expanded++;
            var c = _recs[ci].Tile;
            int f = _recs[ci].G;
            for (int d = 0; d < 4; d++)
            {
                long nx = (long)c.x + Dx[d], ny = (long)c.y + Dy[d];
                if (nx < int.MinValue || nx > int.MaxValue || ny < int.MinValue || ny > int.MaxValue) continue;
                var n = ((int)nx, (int)ny);
                if (n.Item1 < _lo.x || n.Item2 < _lo.y || n.Item1 > _hi.x || n.Item2 > _hi.y) continue;
                if (!_index.TryGetValue(n, out int ni)) ni = Add(n);
                if (!_recs[ni].CostKnown) Ask(ni, n, pop);
                if (_recs[ni].Closed) continue;
                int k = _recs[ni].Cost;
                if (k < 0) continue;
                int ng = f + k;
                if (_recs[ni].HasG && _recs[ni].G <= ng) continue;
                _recs[ni].G = ng; _recs[ni].HasG = true; _recs[ni].Came = c;
                _heap.Push(ng, n);
            }
        }

        private void Ask(int ni, (int x, int y) n, int pop)
        {
            int k = _cost(n.x, n.y, out var fact);
            bool closed = k >= 0 && _opensEdge != null && _opensEdge(n.x, n.y);
            _recs[ni].Cost = k; _recs[ni].Closed = closed; _recs[ni].CostKnown = true; _recs[ni].Ask = _askTile.Count;
            var fold = _askFold.Count == 0 ? default : _askFold[_askFold.Count - 1];
            fold.Add(fact, closed);
            _askTile.Add(n); _askStamp.Add(pop); _askFact.Add(fact); _askFold.Add(fold);
        }
    }

    // Two-pass query for one target on a group's expansions: pass 1 closes base edge walls when enabled; pass 2 opens them only when pass 1 finds no path.
    public sealed class Query
    {
        private readonly Func<bool, Expansion> _exp;
        private readonly (int x, int y) _target;
        private readonly bool _pass1Closed;
        private Expansion _e1, _e2;
        private int _p1 = -1, _p2 = -1, _len1, _len2;
        private bool _found1, _found2, _resolved2, _tracing, _stepped1;
        private List<(int x, int y)> _first, _second, _path;
        private (int x, int y) _trace;
        private int _phase, _reverseIndex;
        private long _ticks1, _ticks2;
        public bool IsCompleted => _phase == 6;
        public bool NeedsFallback { get; private set; }
        public int LastStepWork { get; private set; }
        public List<(int x, int y)> Result { get; private set; }
        public bool UsedEdge { get; private set; }
        public int EdgeClosed { get; private set; }
        public bool FirstCapped { get; private set; }
        public bool AllCapped { get; private set; }
        public int Passes { get; private set; } = 1;
        public double Ms1 => _ticks1 * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        public double Ms2 => _ticks2 * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        public bool FromExisting { get; private set; }
        public long SingleExpanded { get; private set; }
        public Fold Facts { get; private set; }
        public Expansion Pass1 => _e1;
        public Expansion Pass2 => _resolved2 ? _e2 : null;

        public Query(Func<bool, Expansion> expansions, (int x, int y) target, bool pass1Closed)
        {
            _exp = expansions; _target = target; _pass1Closed = pass1Closed;
        }

        // One unit toward the target's pop on an expansion; true when known (found, not found or fallback).
        private bool Resolve(bool pass1, ref Expansion e, ref int pop, ref bool found, ref long ticks)
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                e = _exp(pass1);
                if (e.Settled(_target, out pop, out int ord)) { found = true; SingleExpanded += ord; return true; }
                if (pass1 && _pass1Closed && e.AskedClosed(_target)) { NeedsFallback = true; return true; }
                if (e.Done) { found = false; pop = -1; SingleExpanded += e.Expanded; return true; }
                e.Step();
                if (pass1) _stepped1 = true;
                return false;
            }
            finally { ticks += System.Diagnostics.Stopwatch.GetTimestamp() - began; }
        }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || workBudget <= 0) return IsCompleted;
            while (!IsCompleted && LastStepWork < workBudget)
            {
                LastStepWork++;
                switch (_phase)
                {
                    case 0:
                        if (!Resolve(true, ref _e1, ref _p1, ref _found1, ref _ticks1)) break;
                        FromExisting = !_stepped1;
                        if (NeedsFallback) { _phase = 6; return true; }
                        FirstCapped = !_found1 && _e1.Capped;
                        _len1 = _e1.PrefixLength(_found1 ? _p1 : -1);
                        Facts = _e1.FoldAt(_len1);
                        EdgeClosed = _pass1Closed ? Facts.Closed : 0;
                        if (_found1) { _path = new List<(int x, int y)>(); _trace = _target; _reverseIndex = 0; _phase = 1; }
                        else { _first = null; _phase = 2; }
                        break;
                    case 1:
                    case 4:
                    {
                        bool firstPass = _phase == 1;
                        var e = firstPass ? _e1 : _e2;
                        long began = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (!_tracing)
                        {
                            if (_trace != e.Start) { _path.Add(_trace); _trace = e.Parent(_trace); }
                            else _tracing = true;
                        }
                        else
                        {
                            int other = _path.Count - 1 - _reverseIndex;
                            if (_reverseIndex < other) { var t = _path[_reverseIndex]; _path[_reverseIndex++] = _path[other]; _path[other] = t; }
                            else
                            {
                                _tracing = false;
                                if (firstPass) { _first = _path; _phase = 2; } else { _second = _path; _phase = 5; }
                                _path = null;
                            }
                        }
                        long spent = System.Diagnostics.Stopwatch.GetTimestamp() - began;
                        if (firstPass) _ticks1 += spent; else _ticks2 += spent;
                        break;
                    }
                    case 2:
                        if (_first != null || EdgeClosed == 0) { AllCapped = _first == null && FirstCapped; Finish(_first); }
                        else StartSecond();
                        break;
                    case 3:
                        if (!Resolve(false, ref _e2, ref _p2, ref _found2, ref _ticks2)) break;
                        _resolved2 = true;
                        _len2 = _e2.PrefixLength(_found2 ? _p2 : -1);
                        Facts = AddPass2(Facts);
                        if (_found2) { _path = new List<(int x, int y)>(); _trace = _target; _reverseIndex = 0; _phase = 4; }
                        else { _second = null; _phase = 5; }
                        break;
                    case 5:
                        UsedEdge = _second != null;
                        AllCapped = _second == null && FirstCapped && _e2.Capped;
                        Finish(_second);
                        break;
                }
            }
            return IsCompleted;
        }

        private void StartSecond() { Passes = 2; _phase = 3; }
        private void Finish(List<(int x, int y)> route) { Result = route; _phase = 6; }

        // pass 2's first asks that pass 1 had not asked, in pass 2's order, folded after pass 1's facts
        private Fold AddPass2(Fold fold)
        {
            for (int i = 0; i < _len2; i++)
            {
                int a1 = _e1.AskIndex(_e2.AskTile(i));
                if (a1 >= 0 && a1 < _len1) continue;
                fold.Add(_e2.AskFactAt(i), false);
            }
            return fold;
        }

        // The tiles the separate search asked the cost of, in the order first asked (PlanJob's visited set).
        public IEnumerable<(int x, int y)> Visited()
        {
            if (NeedsFallback || !IsCompleted) yield break;
            for (int i = 0; i < _len1; i++) yield return _e1.AskTile(i);
            if (!_resolved2) yield break;
            for (int i = 0; i < _len2; i++)
            {
                var t = _e2.AskTile(i);
                int a1 = _e1.AskIndex(t);
                if (a1 >= 0 && a1 < _len1) continue;
                yield return t;
            }
        }
    }

    internal sealed class MinHeap   // AITunnelSearch's heap: the same sift order, so equal-cost ties pop alike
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
