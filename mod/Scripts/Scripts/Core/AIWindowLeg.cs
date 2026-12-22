// AIWindowLeg (Core) — 모드성능 S4 (설계 2026-11-23 2-A, 2-B B1, 5-2): the route searches of one decision are bounded to a
// window round the member's tile (Radius 40: 81×81 tiles), so the tiles one decision reads stay ≤ 81² however much of the
// world the member has seen (before: the shared trees and an unreachable / far target's search read every known tile).
//   - A target inside the window: the search as before, in the window. While the old unbounded search pops the target before it
//     expands a tile on the window's edge, the windowed one makes the same pushes and pops (the same route, facts and ties) —
//     an open way of cost < Radius always (merge-search-tests window). Not found while the search reached the edge: no way in the
//     window — a way round outside it is not looked at (the reason says so; a far target's first leg is not given for it).
//   - A target outside the window: the first leg. Of the window's edge tiles the search settled, the one with the least
//     g(edge) + h(edge, target) is the gate; the leg is the search's own route to it. h (B1) is the straight 4-way distance
//     (|dx|+|dy|, a tile costs at least 1), so the leg is exact and the rest is an estimate (the plan says both).
//   - The leg of a walk on its way (S5 segment travel, AILegHint): gates near a place it backed out of carry TabooCost; the
//     direction it went last is kept (a gate within ±90° of the last gate's direction) unless another gate is more than
//     TurnGain (20%) better.
// Unity-free: the search answers through Dist / Parent (AITunnelSearch.FindJob, AITunnelMerge.Expansion,
// AITunnelSearch.SharedSearchJob), all of one finished (exhausted) search.
using System;
using System.Collections.Generic;

public sealed class AILegHint
{
    // the last gate's direction from the start it was picked at (0,0: none) and the places this walk backed out of
    public (int x, int y) LastDir;
    public readonly List<(int x, int y)> Taboo = new List<(int x, int y)>();
    // farleg (design-3-farleg 5-1): the closest straight-line distance to the target this walk has been (AITrip.Moved keeps it);
    // NaN: not a trip yet (the front gate's bound is then the start's own distance). The old Pick does not read it.
    public double Best = double.NaN;
}

public static class AIWindowLeg
{
    public const int Radius = 40;            // Decision window radius (40 tiles, 81x81 grid).
    public const int TabooTiles = 8, TabooCost = 64;   // 설계 5-2 4: 다녀온·되돌아온 곳 둘레 8칸, h에 +64
    public const double TurnGain = 0.2;      // 설계 5-2 3: 방향을 바꾸는 것은 20% 넘게 나을 때만
    public const int MaxTiles = (2 * Radius + 1) * (2 * Radius + 1);

    public delegate bool Dist(int x, int y, out long g);

    static int Sat(long v) => v < int.MinValue ? int.MinValue : v > int.MaxValue ? int.MaxValue : (int)v;
    public static (int x, int y) Lo((int x, int y) c, int r) => (Sat((long)c.x - r), Sat((long)c.y - r));
    public static (int x, int y) Hi((int x, int y) c, int r) => (Sat((long)c.x + r), Sat((long)c.y + r));
    public static bool Inside((int x, int y) c, int r, (int x, int y) t) => Math.Abs((long)t.x - c.x) <= r && Math.Abs((long)t.y - c.y) <= r;
    public static long H((int x, int y) a, (int x, int y) b) => Math.Abs((long)a.x - b.x) + Math.Abs((long)a.y - b.y);
    public static long Chebyshev((int x, int y) a, (int x, int y) b) => Math.Max(Math.Abs((long)a.x - b.x), Math.Abs((long)a.y - b.y));

    // The window's edge tiles in one fixed order (south side west to east, north side, then the west and east columns without the
    // corners): the order breaks ties, so the same search gives the same gate.
    public static IEnumerable<(int x, int y)> Edge((int x, int y) lo, (int x, int y) hi)
    {
        for (long x = lo.x; x <= hi.x; x++) yield return ((int)x, lo.y);
        if (hi.y != lo.y) for (long x = lo.x; x <= hi.x; x++) yield return ((int)x, hi.y);
        for (long y = (long)lo.y + 1; y < hi.y; y++)
        {
            yield return (lo.x, (int)y);
            if (hi.x != lo.x) yield return (hi.x, (int)y);
        }
    }

    public static int Penalty(AILegHint hint, (int x, int y) t)
    {
        if (hint == null) return 0;
        foreach (var p in hint.Taboo) if (Chebyshev(p, t) <= TabooTiles) return TabooCost;
        return 0;
    }

    // ±90° of the last direction: the gate's offset from the start does not point against it
    public static bool SameWay(AILegHint hint, (int x, int y) start, (int x, int y) t)
    {
        if (hint == null || (hint.LastDir.x == 0 && hint.LastDir.y == 0)) return true;
        long dx = (long)t.x - start.x, dy = (long)t.y - start.y;
        return dx * hint.LastDir.x + dy * hint.LastDir.y >= 0;
    }

    public struct Gate
    {
        public bool Found;
        public (int x, int y) Tile;
        public long G, Score;
        public int Settled;   // edge tiles the search settled (0: it never reached the edge — the start's area lies inside); FrontJob: every settled window tile
        public bool Turned;   // the gate is not on the last direction's side (a better one by more than TurnGain)
        public int Tabooed;   // edge tiles that carried the taboo cost
        // farleg (FrontJob only; the old Pick leaves them 0): Front — the gate is a settled tile closer to the target (not an edge
        // tile); GateH its straight-line distance to the target; Candidates the settled tiles that passed the bound; Checked the
        // candidates whose route was looked at; PlanDrift the route's largest straight-line distance past Best. Open (검수 M1): the
        // gate touches unseen ground or the window's edge (the ground goes on past it — not a pocket shut by walls / water);
        // AtEdge: on the window's edge (the rest is past the window)
        public bool Front, Open, AtEdge, Unseen;   // Unseen: unseen ground next to the gate (D5 gives an inside target a leg only then)
        public bool AllDrifted;                    // Candidates > 0, but every candidate's route exceeded DriftTiles
        public bool ConfirmedDetour;               // In-window full route exceeding DriftTiles approved with zero fog ahead
        public bool UnseenFound, UnseenTurned, UnseenAtEdge;
        public (int x, int y) UnseenTile;
        public double UnseenPlanDrift;
        public double GateH, PlanDrift;
        public int Candidates, Checked;
    }

    // The gate of a finished search (see the top). Score = g + h + taboo; with a last direction, the best gate on that side unless
    // the best of all scores less than (1 - TurnGain) of it.
    public static Gate Pick((int x, int y) start, (int x, int y) lo, (int x, int y) hi, (int x, int y) target, Dist dist, AILegHint hint = null)
    {
        var r = new Gate();
        long best = long.MaxValue, bestSame = long.MaxValue; (int x, int y) bt = default, bs = default; long bg = 0, bsg = 0;
        foreach (var e in Edge(lo, hi))
        {
            if (!dist(e.x, e.y, out long g)) continue;
            r.Settled++;
            int pen = Penalty(hint, e);
            if (pen > 0) r.Tabooed++;
            long s = g + H(e, target) + pen;
            if (s < best) { best = s; bt = e; bg = g; }
            if (s < bestSame && SameWay(hint, start, e)) { bestSame = s; bs = e; bsg = g; }
        }
        if (r.Settled == 0) return r;
        r.Found = true;
        if (bestSame != long.MaxValue && !(best < (1.0 - TurnGain) * bestSame)) { r.Tile = bs; r.G = bsg; r.Score = bestSame; r.Turned = false; }
        else { r.Tile = bt; r.G = bg; r.Score = best; r.Turned = !SameWay(hint, start, bt); }
        return r;
    }

    // The route from start (left out) to the gate, through the search's parents. Null when the chain breaks (a search that was not
    // the one the gate came from) or runs longer than the window's tiles.
    public static List<(int x, int y)> Route((int x, int y) start, (int x, int y) gate, Func<(int x, int y), (int x, int y)> parent)
    {
        var path = new List<(int x, int y)>();
        var t = gate;
        while (t != start)
        {
            if (path.Count > MaxTiles + 1) return null;
            path.Add(t);
            t = parent(t);
        }
        path.Reverse();
        return path;
    }


    // ================================================================ farleg (design-3-farleg (c), 사용자 결정 D1·D2·D4·D6; 검수 review-farleg 반영)
    // A tile the search never entered is a wall for it (an unseen tile costs -1, AITunnel ReadFact): with the target in unseen
    // ground the window's edge on the target's side is never reached, and the old Pick gave the gate behind (14/14 live cases).
    // The front gate: of EVERY tile the same finished search settled (not only the edge), the least
    //     g + W·(|dx|+|dy|) + taboo
    // among the tiles closer to the target than the start by more than ProgressMin (straight line) and no farther than
    // Best + DriftTiles (the stop rule's own measure, AITrip) — a tile behind is never a candidate, whatever its score. One rule
    // for walking and digging (D1: a wall's cost 1 + 2·hits against W per tile closer — it digs only when that is quicker).
    //   - 검수 M1: a pocket's end — a candidate next to shut ground (a tool-short wall, water, a blocked tile) and to no unseen ground nor
    //     the window's edge — comes after every other candidate (the same score within each); only when no other has a way
    //   - 검수 H2: every candidate is looked at in that order until one's route stays within Best + DriftTiles (MaxCheck is one
    //     round's size, not a cap: no false "no closer way"); a route's drift is memoised along the search's parents, so all the
    //     checks together walk each settled tile at most once
    //   - the last direction is kept as Pick keeps it (TurnGain); 검수 M2: a taboo place within TabooTiles of the start (the gate
    //     just reached — this plan starts there) does not push the candidates round the start
    // None: no gate — the walk stops at once and says what is on the target's side (D2).
    public const int W = 3, ProgressMin = 4, MaxCheck = 64;   // D6
    public const int DriftTiles = AITrip.DriftTiles;          // the stop rule's +16 (사용자 규칙)
    public const int ScanTiles = 32;   // 검수 M3: one work unit of the scan (the window is MaxTiles / ScanTiles ≈ 206 units)

    // What stops the settled ground on the target's side: an unsettled tile closer to the target than the start (straight line) next to a
    // settled one, counted once. Water is kept apart (D2: crossing it by placing blocks is its own later feature — such a tile can
    // become a crossing cost then; nothing crosses it now).
    public enum Block { Unknown, ToolShort, Water, Other, Immune }
    public delegate Block Classify(int x, int y);
    public struct Facts
    {
        public int Unknown, ToolShort, Water, Other, Immune;
        public bool Any => Unknown + ToolShort + Water + Other + Immune > 0;
    }

    public enum FullRouteVerdict { Accept, RejectFog, ConfirmedDetour }

    // Evaluates an in-window full route during an active trip: routes drifting past DriftTiles are rejected when fog lies ahead, or approved as a confirmed detour when the target side is fully observed.
    public static FullRouteVerdict JudgeFullRoute(List<(int x, int y)> route, (int x, int y) target, AILegHint hint, (int x, int y) start, int unknownFront, out double drift)
    {
        drift = 0;
        if (route == null || hint == null || double.IsNaN(hint.Best)) return FullRouteVerdict.Accept;
        double best = Math.Min(hint.Best, AITrip.Dist(start, target));
        drift = RouteDrift(route, target, best);
        if (drift <= DriftTiles) return FullRouteVerdict.Accept;
        return unknownFront > 0 ? FullRouteVerdict.RejectFog : FullRouteVerdict.ConfirmedDetour;
    }

    // the route's largest straight-line distance past running best (the start is not on it)
    public static double RouteDrift(List<(int x, int y)> route, (int x, int y) target, double best)
    {
        if (route == null || route.Count == 0) return 0;
        double runBest = best;
        double m = double.NegativeInfinity;
        foreach (var t in route)
        {
            double dist = AITrip.Dist(t, target);
            if (dist < runBest) runBest = dist;
            double d = dist - runBest;
            if (d > m) m = d;
        }
        return m;
    }

    // 검수 M3: the job's tables, reused (one per thread; a job takes them at its scan and gives them back when done)
    sealed class Scratch
    {
        internal long[] Heap = new long[256];
        internal readonly Dictionary<(int, int), double> Drift = new Dictionary<(int, int), double>();
        internal readonly List<(int x, int y)> Walk = new List<(int x, int y)>();
    }
    [ThreadStatic] static Stack<Scratch> _pool;   // (a job dropped mid-way keeps its tables: the GC takes them)
    static Scratch TakeScratch() { var p = _pool ?? (_pool = new Stack<Scratch>()); var s = p.Count > 0 ? p.Pop() : new Scratch(); s.Drift.Clear(); s.Walk.Clear(); return s; }
    static void GiveScratch(Scratch s) { s.Drift.Clear(); s.Walk.Clear(); var p = _pool ?? (_pool = new Stack<Scratch>()); if (p.Count < 4) p.Push(s); }

    // The front gate of a finished (run-out) search, resumable: one Step unit is ScanTiles window tiles scanned, or one candidate
    // looked at. It reads the search's distances / parents only (Dist, parent) and classify on tiles next to settled ones — tiles the
    // search itself asked (no new tile reads: one decision's tiles stay ≤ MaxTiles).
    public sealed class FrontJob
    {
        const int IdxBits = 13;   // a window index < MaxTiles (6561) < 2^13
        readonly (int x, int y) _start, _lo, _hi, _target;
        readonly Dist _dist; readonly Func<(int x, int y), (int x, int y)> _parent; readonly AILegHint _hint; readonly Classify _classify;
        readonly (int x, int y) _lastDir;
        readonly List<(int x, int y)> _taboo = new List<(int x, int y)>();   // the hint's taboo places when the job began (검수 L3), less those round the start (M2)
        readonly int _w, _progressMin, _drift;
        readonly bool _wantUnseen;
        readonly double _d0, _best;
        readonly long _width, _count;
        long _scan;
        Scratch _s; int _n;   // the candidates: a binary min-heap of keys (a pocket's end ? 1 : 0) << 62 | score << IdxBits | index
        bool _hasAll, _hasSame, _hasUnseen, _hasUnseenSame; long _allKey, _sameKey, _unseenKey, _unseenSameKey; int _rounds;
        public bool IsCompleted { get; private set; }
        public int LastStepWork { get; private set; }
        public Gate Result;
        public Facts Facts;
        public List<(int x, int y)> Route;   // start (left out) to the gate; null when none
        public List<(int x, int y)> UnseenRoute;   // start (left out) to the best drift-compliant unseen-adjacent gate; null when none
        public double StartH => _d0;
        public double Best => _best;
        public int Rounds => _rounds;   // rounds of MaxCheck candidates looked at

        public FrontJob((int x, int y) start, (int x, int y) lo, (int x, int y) hi, (int x, int y) target, Dist dist, Func<(int x, int y), (int x, int y)> parent,
            AILegHint hint = null, Classify classify = null, int w = W, int progressMin = ProgressMin, int drift = DriftTiles, bool wantUnseen = false)
        {
            _start = start; _lo = lo; _hi = hi; _target = target; _dist = dist; _parent = parent; _hint = hint; _classify = classify;
            _w = w; _progressMin = progressMin; _drift = drift; _wantUnseen = wantUnseen;
            _d0 = AITrip.Dist(start, target);
            _best = hint != null && !double.IsNaN(hint.Best) ? Math.Min(hint.Best, _d0) : _d0;
            if (hint != null) { _lastDir = hint.LastDir; foreach (var p in hint.Taboo) if (Chebyshev(p, start) > TabooTiles) _taboo.Add(p); }
            _width = Math.Max(0, (long)hi.x - lo.x + 1);
            _count = _width * Math.Max(0, (long)hi.y - lo.y + 1);
        }

        int Pen((int x, int y) t) { foreach (var p in _taboo) if (Chebyshev(p, t) <= TabooTiles) return TabooCost; return 0; }
        bool Same((int x, int y) t)
        {
            if (_lastDir.x == 0 && _lastDir.y == 0) return true;
            long dx = (long)t.x - _start.x, dy = (long)t.y - _start.y;
            return dx * _lastDir.x + dy * _lastDir.y >= 0;
        }
        bool InWin(long x, long y) => x >= _lo.x && y >= _lo.y && x <= _hi.x && y <= _hi.y;
        bool Settled(long x, long y, out long g)
        {
            g = 0;
            if (!InWin(x, y)) return false;
            return _dist((int)x, (int)y, out g);
        }
        bool SettledExpanded(long x, long y) => !(x == _target.x && y == _target.y) && Settled(x, y, out _);
        bool Toward(long x, long y) => AITrip.Dist(((int)x, (int)y), _target) < _d0;
        // a settled tile's neighbours: Open — the ground goes on past it (a neighbour outside the window, or one not settled that is unseen
        // ground); Shut — not open and a neighbour is shut ground (a tool-short wall, water, a blocked tile): a pocket's end. A tile whose
        // neighbours are all settled (open ground or walls it digs on) is neither
        bool UnseenAt(long x, long y)
        {
            for (int d = 0; d < 4; d++)
            {
                long nx = x + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = y + (d == 2 ? 1 : d == 3 ? -1 : 0);
                if (InWin(nx, ny) && !Settled(nx, ny, out _) && _classify != null && _classify((int)nx, (int)ny) == Block.Unknown) return true;
            }
            return false;
        }
        int Side(long x, long y)   // 0 open, 1 neither, 2 shut
        {
            bool blocked = false;
            for (int d = 0; d < 4; d++)
            {
                long nx = x + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = y + (d == 2 ? 1 : d == 3 ? -1 : 0);
                if (!InWin(nx, ny)) return 0;
                if (Settled(nx, ny, out _)) continue;
                if (_classify == null || _classify((int)nx, (int)ny) == Block.Unknown) return 0;
                blocked = true;
            }
            return blocked ? 2 : 1;
        }
        (int x, int y) TileOf(long idx) => ((int)(_lo.x + idx % _width), (int)(_lo.y + idx / _width));
        static long Score(long key) => (key >> IdxBits) & ((1L << 48) - 1);
        static bool TierKey(long key) => key >> 62 == 0;   // true: not a pocket's end

        void Push(long key)
        {
            var h = _s.Heap;
            if (_n == h.Length) { Array.Resize(ref _s.Heap, h.Length * 2); h = _s.Heap; }
            int i = _n++;
            while (i > 0) { int p = (i - 1) >> 1; if (h[p] <= key) break; h[i] = h[p]; i = p; }
            h[i] = key;
        }
        long Pop()
        {
            var h = _s.Heap; long top = h[0]; long last = h[--_n];
            int i = 0;
            while (true)
            {
                int c = 2 * i + 1; if (c >= _n) break;
                if (c + 1 < _n && h[c + 1] < h[c]) c++;
                if (h[c] >= last) break;
                h[i] = h[c]; i = c;
            }
            if (_n > 0) h[i] = last;
            return top;
        }

        void ScanOne(long idx)
        {
            long x = _lo.x + idx % _width, y = _lo.y + idx / _width;
            var t = ((int)x, (int)y);
            if (Settled(x, y, out long g))
            {
                Result.Settled++;
                if (t == _target) return;
                double h = AITrip.Dist(t, _target);
                if (!(h < _d0 - _progressMin) || h > _best + _drift) return;
                Result.Candidates++;
                int pen = Pen(t);
                if (pen > 0) Result.Tabooed++;
                long s = Math.Min((1L << 48) - 1, g + _w * H(t, _target) + pen);
                int side = Side(x, y);
                Push((side == 2 ? 1L : 0L) << 62 | s << IdxBits | idx);   // (bit 62: a pocket's end — after every other candidate)
                return;
            }
            if (_classify == null || !Toward(x, y)) return;
            if (!(SettledExpanded(x + 1, y) || SettledExpanded(x - 1, y) || SettledExpanded(x, y + 1) || SettledExpanded(x, y - 1))) return;
            switch (_classify(t.Item1, t.Item2))
            {
                case Block.Unknown: Facts.Unknown++; break;
                case Block.ToolShort: Facts.ToolShort++; break;
                case Block.Water: Facts.Water++; break;
                case Block.Immune: Facts.Immune++; break;
                default: Facts.Other++; break;
            }
        }

        // the route's drift from the start to t (memoised along the parents: each settled tile walked once over all the checks)
        double DriftTo((int x, int y) t)
        {
            var memo = _s.Drift; var walk = _s.Walk; walk.Clear();
            double d = double.NegativeInfinity;
            var c = t;
            int guard = 0;
            while (c != _start)
            {
                if (memo.TryGetValue(c, out double m)) { d = m; break; }
                walk.Add(c);
                if (++guard > MaxTiles + 1) return double.PositiveInfinity;   // a broken chain (not this search's)
                c = _parent(c);
            }
            for (int i = walk.Count - 1; i >= 0; i--) { d = Math.Max(d, AITrip.Dist(walk[i], _target) - _best); memo[walk[i]] = d; }
            return d;
        }

        public bool Step(int workBudget)
        {
            LastStepWork = 0;
            if (IsCompleted || workBudget <= 0) return IsCompleted;
            if (_s == null) _s = TakeScratch();
            while (!IsCompleted && LastStepWork < workBudget)
            {
                LastStepWork++;
                if (_scan < _count)
                {
                    long end = Math.Min(_count, _scan + ScanTiles);
                    for (; _scan < end; _scan++) ScanOne(_scan);
                    continue;
                }
                bool mainDone = _hasAll && _hasSame;
                bool unseenDone = !_wantUnseen || (_hasUnseen && _hasUnseenSame);
                if (_n > 0 && !(mainDone && unseenDone))
                {
                    long key = _s.Heap[0];
                    bool mainCutoff = mainDone || (_hasAll && (TierKey(_allKey) && !TierKey(key) || Score(key) * (1.0 - TurnGain) > Score(_allKey)));
                    bool unseenCutoff = unseenDone || !TierKey(key) || (_hasUnseen && Score(key) * (1.0 - TurnGain) > Score(_unseenKey));
                    if (mainCutoff && unseenCutoff) { _n = 0; continue; }
                    Pop();
                    if (Result.Checked++ % MaxCheck == 0) _rounds++;
                    var t = TileOf(key & ((1L << IdxBits) - 1));
                    if (DriftTo(t) > _drift) continue;
                    if (!_hasAll) { _hasAll = true; _allKey = key; }
                    if (!_hasSame && Same(t) && TierKey(key) == TierKey(_allKey)) { _hasSame = true; _sameKey = key; }
                    if (_wantUnseen && TierKey(key) && (!_hasUnseen || !_hasUnseenSame) && UnseenAt(t.Item1, t.Item2))
                    {
                        if (!_hasUnseen) { _hasUnseen = true; _unseenKey = key; }
                        if (!_hasUnseenSame && Same(t)) { _hasUnseenSame = true; _unseenSameKey = key; }
                    }
                    continue;
                }
                Finish();
            }
            return IsCompleted;
        }

        void Finish()
        {
            IsCompleted = true;
            if (_hasAll)
            {
                long k; bool turned;
                if (_hasSame && !(Score(_allKey) < (1.0 - TurnGain) * Score(_sameKey))) { k = _sameKey; turned = false; }
                else { k = _allKey; turned = !Same(TileOf(_allKey & ((1L << IdxBits) - 1))); }
                var t = TileOf(k & ((1L << IdxBits) - 1));
                Settled(t.Item1, t.Item2, out long g);
                Result.Found = true; Result.Front = true; Result.Turned = turned;
                Result.Tile = t; Result.G = g; Result.Score = Score(k);
                Result.GateH = AITrip.Dist(t, _target); Result.PlanDrift = DriftTo(t);
                Result.Open = Side(t.Item1, t.Item2) == 0; Result.Unseen = UnseenAt(t.Item1, t.Item2);
                Result.AtEdge = t.Item1 == _lo.x || t.Item1 == _hi.x || t.Item2 == _lo.y || t.Item2 == _hi.y;
                Route = AIWindowLeg.Route(_start, t, _parent);
            }
            else if (Result.Candidates > 0)
            {
                Result.AllDrifted = true;
            }
            if (_hasUnseen)
            {
                long uk; bool uturned;
                if (_hasUnseenSame && !(Score(_unseenKey) < (1.0 - TurnGain) * Score(_unseenSameKey))) { uk = _unseenSameKey; uturned = false; }
                else { uk = _unseenKey; uturned = !Same(TileOf(_unseenKey & ((1L << IdxBits) - 1))); }
                var ut = TileOf(uk & ((1L << IdxBits) - 1));
                Result.UnseenFound = true; Result.UnseenTile = ut; Result.UnseenTurned = uturned;
                Result.UnseenPlanDrift = DriftTo(ut);
                Result.UnseenAtEdge = ut.Item1 == _lo.x || ut.Item1 == _hi.x || ut.Item2 == _lo.y || ut.Item2 == _hi.y;
                UnseenRoute = AIWindowLeg.Route(_start, ut, _parent);
            }
            GiveScratch(_s); _s = null;
        }
    }

    public static Gate PickToward((int x, int y) start, (int x, int y) lo, (int x, int y) hi, (int x, int y) target, Dist dist, Func<(int x, int y), (int x, int y)> parent,
        out Facts facts, out List<(int x, int y)> route, AILegHint hint = null, Classify classify = null, int w = W, int progressMin = ProgressMin)
    {
        var j = new FrontJob(start, lo, hi, target, dist, parent, hint, classify, w, progressMin);
        while (!j.Step(int.MaxValue)) { }
        facts = j.Facts; route = j.Route;
        return j.Result;
    }

    // ---- the words (D2·D4): what is on the target's side — the unseen ground first; a tool-short wall is said to block only when
    // it is on the target's side (toolShortAll: every one the search met; the rest are said not to be on the target's side)
    public static string BlockWords(Facts f, int toolShortAll = 0, string example = "", int damage = -1, bool allDrifted = false)
    {
        var parts = new List<string>();
        if (allDrifted) parts.Add($"가까워지는 후보가 모두 헤맴 상한(+{DriftTiles}칸)을 넘음");
        if (f.Unknown > 0) parts.Add($"목표 쪽은 아직 못 본 땅(경계 {f.Unknown}칸)");
        string dmg = damage >= 0 ? $"추정 피해 {damage}" : "";
        if (f.ToolShort > 0) parts.Add($"목표 쪽 도구 부족 벽 {f.ToolShort}개{Paren(example, dmg)}");
        if (f.Immune > 0) parts.Add($"목표 쪽 피해 면역(보호) 벽 {f.Immune}개");
        if (f.Water > 0) parts.Add($"목표 쪽 물·구덩이 {f.Water}칸");
        if (f.Other > 0) parts.Add($"목표 쪽 막힌 칸(물체·문·닫은 벽) {f.Other}칸");
        if (parts.Count == 0) parts.Add("목표 쪽으로 이어진 아는 칸 없음");
        int rest = toolShortAll - f.ToolShort;
        if (rest > 0 && f.ToolShort == 0) parts.Add($"그 밖에 본, 지금 가진 캐는 도구로 못 캐는 벽 {rest}개{Paren(dmg, "")}는 목표 쪽 길목이 아님");
        return string.Join("; ", parts);
    }
    public static string BlockWordsShape(Facts f, int toolShortAll = 0, string example = "", int damage = -1, bool allDrifted = false)
    {
        var parts = new List<string>();
        if (allDrifted) parts.Add("가까워지는 후보가 모두 헤맴 상한(+#칸)을 넘음");
        if (f.Unknown > 0) parts.Add("목표 쪽은 아직 못 본 땅(경계 #칸)");
        string dmg = damage >= 0 ? "추정 피해 #" : "";
        if (f.ToolShort > 0) parts.Add($"목표 쪽 도구 부족 벽 #개{Paren(example, dmg)}");
        if (f.Immune > 0) parts.Add("목표 쪽 피해 면역(보호) 벽 #개");
        if (f.Water > 0) parts.Add("목표 쪽 물·구덩이 #칸");
        if (f.Other > 0) parts.Add("목표 쪽 막힌 칸(물체·문·닫은 벽) #칸");
        if (parts.Count == 0) parts.Add("목표 쪽으로 이어진 아는 칸 없음");
        int rest = toolShortAll - f.ToolShort;
        if (rest > 0 && f.ToolShort == 0) parts.Add($"그 밖에 본, 지금 가진 캐는 도구로 못 캐는 벽 #개{Paren(dmg, "")}는 목표 쪽 길목이 아님");
        return string.Join("; ", parts);
    }
    // TUNNEL-SEG's farleg part (F0 계측, design-3-farleg 4-1·6-5): the gate the leg took (kind, its straight-line h, the leg's drift
    // past the closest, the old gate's score) and the front gate beside it with what stops the known ground on the target's side
    public static string SegWords(bool frontUsed, double gateH, double planDrift, long gateScore, Gate front, Facts f)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        string fr = !front.Found ? "front=none"
            : $"front=({front.Tile.x},{front.Tile.y}) frontH={front.GateH.ToString("F0", c)} frontG={front.G} frontScore={front.Score} frontDrift={front.PlanDrift.ToString("F0", c)} frontTurned={(front.Turned ? 1 : 0)}";
        return $" kind={(frontUsed ? "front" : "edge")} gateH={gateH.ToString("F0", c)} planDrift={planDrift.ToString("F0", c)} gateScore={gateScore} {fr} cands={front.Candidates} checked={front.Checked} settled={front.Settled}"
            + $" unknownFront={f.Unknown} toolShortFront={f.ToolShort} waterFront={f.Water} otherFront={f.Other}"
            + (front.AllDrifted ? " allDrifted=1" : "");
    }
    // TUNNEL-DIG (F0, D1 "캐는 게 더 빠를 때만"): a wall mined on a trip — the search's cost of it (1 + 2·hits, AITunnel CostOf) and
    // the time it took as walking tiles (secs × walk speed); ratio > 1: digging is slower than the cost says (the rule digs too much)
    public static int DigCost(int hits) => 1 + 2 * hits;
    public static string DigWords(string key, int x, int y, string obj, int hits, double secs, double walkSpeed)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        double tiles = secs * walkSpeed;
        return $"TUNNEL-DIG trip={key} wall=({x},{y}) obj={obj} hits={hits} cost={DigCost(hits)} secs={secs.ToString("F2", c)} walkTiles={tiles.ToString("F1", c)} ratio={(tiles / DigCost(hits)).ToString("F2", c)}";
    }
    static string Paren(string a, string b) { string s = string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + ", " + b; return s == "" ? "" : $"({s})"; }
    public static string FactsShort(Facts f) => $"u{f.Unknown}/t{f.ToolShort}/w{f.Water}/o{f.Other}";
    public const string NoCloserHead ="목표 쪽으로 아는 땅에서 더 가까워질 길 없음";
}
