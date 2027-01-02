// AIHomeMap (Core) — 모드성능 S3 (설계 2026-11-23 2-B C · 4-2 · 7절 Q4 (a) "물러나기 길은 늘 정확하게"): the home distance map.
// A cheapest-cost field TO one tile (the retreat point) over a tile cost (the walk-only cost of the retreat search: < 0 no way),
// built from the source outward (a Dijkstra run backwards: a tile's distance is the cost of every tile entered after it, the
// source included — the forward search's path cost from that tile). A tile keeps the direction of its next tile toward home,
// so the first leg of the way home from anywhere is read by following it (O(leg)), not searched to the end.
//   - built in work units (one unit = one heap pop, at most four cost reads), so a frame budget runs it (AIPathLanes)
//   - a tile's answer is FINAL once its distance is at most the heap's smallest key (Dijkstra: nothing left can lower it).
//     A query (Leg) answers from final tiles only, so a map still building already answers near home, and far tiles in the
//     order of their distance: the work before a tile is final is the forward search's own work to it
//   - a tile whose cost changed (TileChanged) is repaired in place: cheaper or newly open → its distance from its neighbours
//     and its neighbours through it again (decreases spread by the same heap); dearer or closed → the tiles whose way home ran
//     through it (its subtree of next directions) are emptied and seeded again from their other neighbours. Exact either way:
//     the distances equal a fresh build of the changed costs (core-tests HM*)
//   - 모드성능 검수 2 H1: TileChanged only reads the cost and queues the change (O(1), nothing allocated); Step does the repair in
//     work units before any heap pop (one unit = one tile of the subtree found and emptied, or one tile seeded again), so a frame
//     budget cuts it as it cuts the build. While changes wait, the frontier is held at the lowest distance a waiting change can
//     touch (RepairFloor): every tile whose answer it may change (its subtree: farther than it) is not final and asks NotReady;
//     a tile at or under it keeps its exact answer. The subtree list is the map's own, reused (no allocation per repair)
//   - costs are read once per tile and kept (a byte); a change must be told (TileChanged); the caller re-checks a leg's tiles
//   - storage in 32x32 blocks: a distance (int), the cost (byte) and the next direction (byte) per tile, 6 B (6 KB a block)
// Unity-free (core-tests HM*, merge-search-tests home: the real AITunnel walk-only plans against it).
using System;
using System.Collections.Generic;

public sealed class AIHomeMap
{
    public const int Shift = 5, Side = 1 << Shift, Mask = Side - 1, Cells = Side * Side;
    public const int None = int.MaxValue;
    public const int DefaultMaxTiles = 262144;
    const byte NotRead = 255, Blocked = 254, NoNext = 255, AtSource = 4;
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    internal sealed class Block
    {
        public readonly int[] D = new int[Cells];
        public readonly byte[] C = new byte[Cells];
        public readonly byte[] N = new byte[Cells];
        public Block() { Reset(); }
        public void Reset() { for (int i = 0; i < Cells; i++) { D[i] = None; C[i] = NotRead; N[i] = NoNext; } }
    }
    // 모드성능2 R1 (design-2.md R4-2): the blocks of maps dropped (a slot's map swapped for its fresh one, a fresh one dropped, a
    // map begun again) kept for the next build instead of new ones (6 KB each, a far map ~100-256 every 60 s refresh). A block
    // taken is reset to the values of a new one, so a map built on reused blocks is the map built on new ones (core-tests HM8).
    // One pool per member's slots (AIHomeSlots), main thread only; at most Max blocks kept (the rest are left to the GC).
    public sealed class BlockPool
    {
        public const int DefaultMax = 320;
        private readonly Stack<Block> _free = new Stack<Block>();
        private readonly int _max;
        public int Taken, Reused, Returned;
        public int Kept => _free.Count;
        public BlockPool(int max = DefaultMax) { _max = max; }
        internal Block Take() { Taken++; if (_free.Count == 0) return new Block(); Reused++; var b = _free.Pop(); b.Reset(); return b; }
        internal void Give(Block b) { if (_free.Count < _max) { _free.Push(b); Returned++; } }
    }
    struct Item { public int Key, Seq, X, Y; }

    public enum Answer { Ready, NotReady, Unreachable, Capped, NoSource }

    private readonly Func<int, int, int> _cost;
    private readonly int _maxTiles;
    private Dictionary<long, Block> _blocks = new Dictionary<long, Block>();
    private long _lastKey = long.MinValue; private Block _last;
    private readonly List<Item> _heap = new List<Item>();
    private int _seq;
    public (int x, int y) Source { get; private set; }
    public bool HasSource { get; private set; }
    public int Tiles { get; private set; }          // tiles with a distance
    public bool Capped { get; private set; }        // a tile was left out at the tile cap
    public long Pops { get; private set; }          // work units run (heap pops) since Begin
    public long CostReads { get; private set; }
    public int Repairs { get; private set; }        // cost changes repaired since Begin
    public long Reset { get; private set; }         // tiles emptied by closed / dearer tiles since Begin
    // 검수 2 H1: the waiting changes (FIFO) and the repair in hand (the subtree being emptied, then seeded); RepairFloor: the lowest
    // distance a waiting change can touch (None: none waits); RepairWork: work units the repairs took since Begin
    struct Change { public int X, Y; public bool Dearer; }
    private readonly List<Change> _changes = new List<Change>();
    private int _changeAt;
    private readonly List<(int x, int y)> _sub = new List<(int x, int y)>();
    private int _subPhase, _subAt, _subFrom;   // 0 none, 1 find and empty, 2 seed
    private int _floor = None;
    public long RepairWork { get; private set; }
    public bool Repairing => _changeAt < _changes.Count || _subPhase != 0;
    public int RepairFloor => _floor;
    public int RepairsWaiting => _changes.Count - _changeAt + (_subPhase != 0 ? 1 : 0);
    public int Blocks => _blocks.Count;
    public long Bytes => (long)_blocks.Count * (Cells * 6 + 64) + (long)_heap.Capacity * 16;
    public bool Idle { get { CleanTop(); return _heap.Count == 0 && !Repairing; } }

    private readonly BlockPool _pool;
    public AIHomeMap(Func<int, int, int> cost, int maxTiles = DefaultMaxTiles, BlockPool pool = null) { _cost = cost; _maxTiles = maxTiles; _pool = pool; }
    // the map is dropped: its blocks go back to the pool and it answers nothing (NoSource) — a holder never reads reused blocks
    public void Release() { Clear(); }

    // ---- storage
    static long KeyOf(int x, int y) => ((long)(x >> Shift) << 32) ^ (uint)(y >> Shift);
    Block BlockOf(int x, int y, bool make)
    {
        long k = KeyOf(x, y);
        if (k == _lastKey && _last != null) return _last;
        if (!_blocks.TryGetValue(k, out var b))
        {
            if (!make) return null;
            _blocks.Add(k, b = _pool != null ? _pool.Take() : new Block());
        }
        _lastKey = k; _last = b;
        return b;
    }
    static int Idx(int x, int y) => ((x & Mask) << Shift) | (y & Mask);
    public int DistAt(int x, int y) { var b = BlockOf(x, y, false); return b == null ? None : b.D[Idx(x, y)]; }
    // the kept cost of a tile (read once): < 0 no way
    public int CostAt(int x, int y)
    {
        var b = BlockOf(x, y, true); int i = Idx(x, y);
        byte c = b.C[i];
        if (c == NotRead) { int v = _cost(x, y); CostReads++; b.C[i] = c = Enc(v); }
        return Dec(c);
    }
    // a way's tile costs 1..253 (the walk costs 1, a door 2): a 0 would make a way of no cost (no order to the field)
    static byte Enc(int v) => v < 0 ? Blocked : v == 0 || v >= Blocked ? throw new ArgumentOutOfRangeException(nameof(v), "a home map tile cost is 1..253") : (byte)v;
    static int Dec(byte c) => c == Blocked ? -1 : c;
    // the direction index of the tile's next tile toward home (0..3), 4 the source, -1 none
    public int NextDir(int x, int y) { var b = BlockOf(x, y, false); if (b == null) return -1; byte n = b.N[Idx(x, y)]; return n == NoNext ? -1 : n; }

    // ---- the build
    public void Clear()
    {
        if (_pool != null) { foreach (var b in _blocks.Values) _pool.Give(b); _blocks.Clear(); }   // 모드성능2 R1: back to the pool
        else _blocks = new Dictionary<long, Block>();
        _last = null; _lastKey = long.MinValue;
        _heap.Clear(); if (_heap.Capacity > 4096) _heap.Capacity = 4096;
        _seq = 0; Tiles = 0; Capped = false; Pops = 0; CostReads = 0; Repairs = 0; Reset = 0; HasSource = false;
        _changes.Clear(); _changeAt = 0; _sub.Clear(); if (_sub.Capacity > 65536) _sub.Capacity = 4096; _subPhase = 0; _floor = None; RepairWork = 0;
    }
    private bool _hasGoal;
    private (int x, int y) _goal;
    private int H(int x, int y) => _hasGoal ? Math.Abs(x - _goal.x) + Math.Abs(y - _goal.y) : 0;
    public void Begin((int x, int y) source) => Begin(source, default, false);
    public void Begin((int x, int y) source, (int x, int y) goal) => Begin(source, goal, true);
    private void Begin((int x, int y) source, (int x, int y) goal, bool hasGoal)
    {
        Clear();
        _hasGoal = hasGoal;
        _goal = goal;
        Source = source; HasSource = true;
        if (CostAt(source.x, source.y) < 0) return;   // the forward search never enters a closed target: no way to it from anywhere
        var b = BlockOf(source.x, source.y, true); int i = Idx(source.x, source.y);
        b.D[i] = 0; b.N[i] = AtSource; Tiles = 1;
        Push(0, source.x, source.y);
    }

    // runs up to workBudget units; true when nothing is left (the map is final everywhere)
    public bool Step(int workBudget)
    {
        int work = 0;
        while (work < workBudget && Repairing) { RepairUnit(); work++; RepairWork++; }   // 검수 2 H1: the waiting repairs first, in units
        if (Repairing) return false;
        while (work < workBudget)
        {
            if (_heap.Count == 0) return true;
            var it = PopTop(); work++; Pops++;
            var b = BlockOf(it.X, it.Y, false);
            int g = b == null ? None : b.D[Idx(it.X, it.Y)];
            if (g == None || g + H(it.X, it.Y) != it.Key) continue;   // a stale entry (lowered since, or emptied)
            int cu = CostAt(it.X, it.Y);
            if (cu < 0) continue;
            int nd = g + cu;
            for (int d = 0; d < 4; d++) Offer(it.X + Dx[d], it.Y + Dy[d], nd, (byte)(d ^ 1));
        }
        CleanTop();
        return _heap.Count == 0;
    }
    // w's way home through its neighbour in direction next costs nd
    void Offer(int wx, int wy, int nd, byte next)
    {
        if (CostAt(wx, wy) < 0) return;
        var wb = BlockOf(wx, wy, true); int wi = Idx(wx, wy);
        if (nd >= wb.D[wi]) return;
        if (wb.D[wi] == None) { if (Tiles >= _maxTiles) { Capped = true; return; } Tiles++; }
        wb.D[wi] = nd; wb.N[wi] = next;
        Push(nd, wx, wy);
    }

    // ---- repairs
    // the tile's cost may have changed (a wall dug or placed, a door, a remembered blocked tile): read it again and repair.
    // true when it changed. A tile never read is not part of any way (nothing to repair).
    public bool TileChanged(int x, int y)
    {
        if (!HasSource) return false;
        var b = BlockOf(x, y, false); if (b == null) return false;
        int i = Idx(x, y);
        if (b.C[i] == NotRead) return false;
        int oc = Dec(b.C[i]), nc = _cost(x, y); CostReads++;
        if (nc == oc) return false;
        b.C[i] = Enc(nc); Repairs++;
        bool dearer = nc < 0 || oc >= 0 && nc > oc;
        if (dearer && b.D[i] == None) return true;   // not on any way home: nothing to repair (its cost is kept)
        // 검수 2 H1: the lowest distance this change can touch, until it is repaired: its own (its subtree, or the tiles a cheaper way
        // through it lowers, are all farther); a newly open tile with no distance: its nearest neighbour's (its way home goes through one)
        int floor = b.D[i];
        if (floor == None) for (int d = 0; d < 4; d++) { int dv = DistAt(x + Dx[d], y + Dy[d]); if (dv < floor) floor = dv; }
        if (floor != None && floor < _floor) _floor = floor;
        if (dearer && nc < 0)
        {
            // closed: it leaves the map now (its distance would read final through a tile that is shut); its subtree waits
            b.D[i] = None; b.N[i] = NoNext; Tiles--; Reset++;
        }
        _changes.Add(new Change { X = x, Y = y, Dearer = dearer });
        return true;
    }
    // one unit of the waiting repairs (Step, before the heap)
    void RepairUnit()
    {
        if (_subPhase == 0)
        {
            var c = _changes[_changeAt++];
            if (_changeAt == _changes.Count) { _changes.Clear(); _changeAt = 0; }
            var cb = BlockOf(c.X, c.Y, false); int ci = Idx(c.X, c.Y);
            if (!c.Dearer)
            {
                if (cb.D[ci] != None) Push(cb.D[ci], c.X, c.Y);   // its neighbours through it are cheaper now
                else Seed(c.X, c.Y);                             // newly open: its own way home from its neighbours
            }
            else
            {
                // dearer or closed: the tiles whose way home entered it are found (through their next directions) and emptied, then
                // seeded again from the neighbours that keep their way; the tile itself keeps its distance unless it is closed
                _sub.Clear(); _sub.Add((c.X, c.Y)); _subAt = 0; _subFrom = cb.D[ci] == None ? 0 : 1; _subPhase = 1;
            }
            if (!Repairing) _floor = None;
            return;
        }
        if (_subPhase == 1)
        {
            var t = _sub[_subAt];
            for (int d = 0; d < 4; d++)
            {
                int nx = t.x + Dx[d], ny = t.y + Dy[d];
                var nb = BlockOf(nx, ny, false); if (nb == null) continue;
                int ni = Idx(nx, ny);
                if (nb.D[ni] != None && nb.N[ni] == (d ^ 1)) _sub.Add((nx, ny));
            }
            if (_subAt >= 1)
            {
                var tb = BlockOf(t.x, t.y, false); int ti = Idx(t.x, t.y);
                if (tb.D[ti] != None) { tb.D[ti] = None; tb.N[ti] = NoNext; Tiles--; Reset++; }
            }
            if (++_subAt >= _sub.Count) { _subPhase = 2; _subAt = _subFrom; }
            return;
        }
        if (_subAt < _sub.Count) { var t = _sub[_subAt++]; Seed(t.x, t.y); }
        if (_subAt >= _sub.Count)
        {
            _subPhase = 0; _sub.Clear();
            if (!Repairing) _floor = None;
        }
    }
    // an open tile's way home from its neighbours that have one; pushed when found. (A neighbour seeded earlier in the same repair
    // holds a real way's cost, so taking it only bounds the distance from above: the heap then lowers it to the exact one.)
    void Seed(int x, int y)
    {
        if (CostAt(x, y) < 0) return;
        if (x == Source.x && y == Source.y) { var sb = BlockOf(x, y, true); int si = Idx(x, y); if (sb.D[si] == None) { sb.D[si] = 0; sb.N[si] = AtSource; Tiles++; Push(0, x, y); } return; }
        int best = None; byte next = NoNext;
        for (int d = 0; d < 4; d++)
        {
            int vx = x + Dx[d], vy = y + Dy[d];
            int dv = DistAt(vx, vy); if (dv == None) continue;
            int c = dv + CostAt(vx, vy);
            if (c < best) { best = c; next = (byte)d; }
        }
        if (best == None) return;
        var b = BlockOf(x, y, true); int i = Idx(x, y);
        if (best >= b.D[i]) return;
        if (b.D[i] == None) { if (Tiles >= _maxTiles) { Capped = true; return; } Tiles++; }
        b.D[i] = best; b.N[i] = next;
        Push(best, x, y);
    }

    // ---- the query
    // the smallest key still waiting (None when nothing waits): a tile at or under it is final
    public int Frontier { get { CleanTop(); int h = _heap.Count == 0 ? None : _heap[0].Key; return Repairing && _floor < h ? _floor : h; } }
    public bool Final(int x, int y) { int d = DistAt(x, y); return d != None && d + H(x, y) <= Frontier; }

    // The first maxTiles tiles of the cheapest way from start to the source, start not included (as AITunnel's plan path), into
    // way; total: that whole way's cost (every tile entered); reached: the way given ends at the source. The start's own cost
    // does not matter (a walk starts where it stands, as the forward search). Ready only from final tiles; NotReady while work
    // waits that could still give a cheaper way; Unreachable: the map is complete and no neighbour of start has a way home.
    public Answer Leg((int x, int y) start, int maxTiles, List<(int x, int y)> way, out int total, out bool reached)
    {
        way?.Clear(); total = None; reached = false;
        if (!HasSource) return Answer.NoSource;
        if (start.x == Source.x && start.y == Source.y) { total = 0; reached = true; return Answer.Ready; }
        int front = Frontier;
        int best = None, bd = -1;
        for (int d = 0; d < 4; d++)
        {
            int vx = start.x + Dx[d], vy = start.y + Dy[d];
            int dv = DistAt(vx, vy);
            if (dv == None || dv + H(vx, vy) > front) continue;   // none, or not final yet
            int c = dv + CostAt(vx, vy);
            if (c < best) { best = c; bd = d; }
        }
        // A* needs a settled start cost. Dijkstra can also answer one step beyond the frontier.
        if (front != None && (best == None || (_hasGoal ? best + H(start.x, start.y) > front : best > front + 1)))
            return Answer.NotReady;
        if (best == None) return Capped ? Answer.Capped : Answer.Unreachable;
        total = best;
        int x = start.x + Dx[bd], y = start.y + Dy[bd];
        while (true)
        {
            way?.Add((x, y));
            int n = NextDir(x, y);
            if (n == AtSource) { reached = true; break; }
            if (n < 0 || way == null || way.Count >= maxTiles) break;
            x += Dx[n]; y += Dy[n];
        }
        return Answer.Ready;
    }

    // Equal A* keys prefer the goal. Dijkstra ties keep insertion order.
    void Push(int key, int x, int y)
    {
        _heap.Add(new Item { Key = key + H(x, y), Seq = _seq++, X = x, Y = y });
        int i = _heap.Count - 1;
        while (i > 0) { int up = (i - 1) / 2; if (!Less(_heap[i], _heap[up])) break; var t = _heap[up]; _heap[up] = _heap[i]; _heap[i] = t; i = up; }
    }
    bool Less(Item a, Item b)
    {
        if (a.Key != b.Key) return a.Key < b.Key;
        if (_hasGoal)
        {
            int ha = H(a.X, a.Y), hb = H(b.X, b.Y);
            if (ha != hb) return ha < hb;
        }
        return a.Seq < b.Seq;
    }
    Item PopTop()
    {
        var top = _heap[0];
        var last = _heap[_heap.Count - 1];
        _heap.RemoveAt(_heap.Count - 1);
        if (_heap.Count > 0)
        {
            _heap[0] = last;
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < _heap.Count && Less(_heap[l], _heap[m])) m = l;
                if (r < _heap.Count && Less(_heap[r], _heap[m])) m = r;
                if (m == i) break;
                var t = _heap[m]; _heap[m] = _heap[i]; _heap[i] = t; i = m;
            }
        }
        return top;
    }
    // stale entries on top (lowered since, or emptied) are dropped so the frontier is a waiting tile's key
    void CleanTop()
    {
        while (_heap.Count > 0)
        {
            var it = _heap[0];
            var b = BlockOf(it.X, it.Y, false);
            int g = b == null ? None : b.D[Idx(it.X, it.Y)];
            if (g != None && g + H(it.X, it.Y) == it.Key) return;
            PopTop();
        }
        if (_heap.Capacity > 65536) _heap.Capacity = 4096;
    }
}
