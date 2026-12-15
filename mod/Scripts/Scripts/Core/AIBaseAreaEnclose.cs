// AIBaseAreaEnclose — the base range judgement's enclosure (map version 3): the person's traces round the base point are linked,
// an enclosure E is drawn round them, the open land outside E is closed (the enclosure wall, "가둠 벽"), and inside E the narrow
// necks between walls (natural walls too) are cut. Unity-free: core-tests BASEAREAENCLOSE.
//   traces    a strong object (StrongKinds, not a scene object) or a door, laid floor '=' (rails not), a made wall 'B' or a fence 'f'
//             (not one of a ruin: within SceneNear of a scene point or next to a scene object), a wall the placed-wall ledger holds.
//             Torches and lamps are not traces (put up while exploring).
//   link      from the base point, every trace within Link (Chebyshev) of the base point or of a trace already linked, until none is
//             added; a trace far from the others is left out
//   E         the square of Seed round the base point and the square of Margin round each linked trace; an open stretch outside E that
//             E surrounds on all four sides (a room's empty middle) joins E
//   ring      the open tiles outside E — no zone's tiles: the zones end at E's border
//   necks     inside E, an open run 1~2 tiles across (x or y) with a closing end on both sides (a wall, a fence, a door, lava, a gap, the
//             ring) and the wall line going on past one end; kept only where it cuts: the regions it touches (the ring counts as one
//             region of no end) are 2 or more and each but the largest has NeckSideMin tiles or more; the group with the base point open
//   wider     a linked trace (the base point too) within WiderMargin of the window's edge, or Seed reaching the window's edge — the
//             judgement reads the next window
using System;
using System.Collections.Generic;

public sealed class AreaEnclose
{
    public bool[] InE;                                           // tile index → in E
    public readonly HashSet<int> Ring = new HashSet<int>();      // the open tiles outside E (the enclosure wall)
    public readonly HashSet<int> Necks = new HashSet<int>();     // the necks cut inside E
    public readonly List<(int x, int y)> Linked = new List<(int x, int y)>();          // the linked trace tiles (the base point not in it)
    public readonly List<(int x, int y)> LinkedStrong = new List<(int x, int y)>();    // one tile of each linked strong object (doors too)
    public readonly List<(int x, int y)> LinkedFloor = new List<(int x, int y)>();     // the linked laid floor tiles (rails not)
    public int X0, Y0, X1, Y1;                                   // E's box
    public int Holes;                                            // open tiles E surrounded (joined E)
    public bool Wider; public string WiderWhy = "";
    /// <summary>No trace linked to the base point (the core room alone decides the range then).</summary>
    public bool NoTrace => Linked.Count == 0;
    /// <summary>The farthest of E's box from the base point (Chebyshev) — the watch reads at least this far plus WiderMargin.</summary>
    public int Reach(int bx, int by) => Math.Max(Math.Max(bx - X0, X1 - bx), Math.Max(by - Y0, Y1 - by));
}

public static class AIBaseAreaEnclose
{
    public const int Seed = 16;            // S: the square round the base point
    public const int Margin = 6;           // M: round each linked trace
    public const int Link = 12;            // L: a trace this near the base point or a linked trace is linked
    public const int WiderMargin = Link > Margin ? Link : Margin;   // max(L, M): a linked trace this near the window's edge → the next window
    public const int NeckSideMin = 16;     // a neck cuts off no side smaller than this (design-gapwall.md 2장: a field row, a wall niche)
    public const int NeckPassMax = 256;
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    /// <summary>The enclosure of an input (gaps: the person-made gaps already closed, GapTiles; null none).</summary>
    public static AreaEnclose Of(AreaInput a, HashSet<int> gaps)
    {
        var e = new AreaEnclose();
        if (a == null) return e;
        int n = a.n, all = n * n;
        char C(int ci) => a.rows[n - 1 - ci / n][ci % n];
        int I(int ix, int iy) => (iy - a.loY) * n + (ix - a.loX);
        e.InE = new bool[all];

        // the traces (tile, kind: 0 floor, 1 a strong object's tile (its index), 2 a wall / fence / ledger wall)
        var sceneTiles = new HashSet<(int x, int y)>();
        foreach (var o in a.objects) if (o.scene) foreach (var t in o.tiles) sceneTiles.Add(t);
        bool Ruin(int rx, int ry)
        {
            foreach (var s in a.scenes) if (Math.Max(Math.Abs(s.x - rx), Math.Abs(s.y - ry)) <= AIBaseAreaMap.SceneNear) return true;
            for (int k = 0; k < 4; k++) if (sceneTiles.Contains((rx + Dx[k], ry + Dy[k]))) return true;
            return false;
        }
        var tx = new List<int>(); var ty = new List<int>(); var tk = new List<int>(); var tobj = new List<int>();
        void Add(int ax, int ay, int kind, int obj) { if (!a.In(ax, ay)) return; tx.Add(ax); ty.Add(ay); tk.Add(kind); tobj.Add(obj); }
        for (int oi = 0; oi < a.objects.Count; oi++)
        {
            var o = a.objects[oi];
            if (o.scene || !(AIBaseAreaMap.StrongKinds.Contains(o.kind) || o.kind == "door" || o.kind == "owndoor")) continue;
            foreach (var t in o.tiles) Add(t.x, t.y, 1, oi);
        }
        for (int i = 0; i < all; i++)
        {
            char c = C(i); int x = a.loX + i % n, y = a.loY + i / n;
            if (c == '=' && !a.rails.Contains((x, y))) Add(x, y, 0, -1);
            else if ((c == 'B' || c == 'f') && !Ruin(x, y)) Add(x, y, 2, -1);
        }
        foreach (var p in a.placedWalls) Add(p.x, p.y, 2, -1);

        // the link: from the base point, by buckets of Link
        int T = tx.Count;
        var linked = new bool[T];
        var buckets = new Dictionary<(int, int), List<int>>();
        (int, int) B(int bx0, int by0) => ((int)Math.Floor((double)bx0 / Link), (int)Math.Floor((double)by0 / Link));
        for (int i = 0; i < T; i++) { var k = B(tx[i], ty[i]); if (!buckets.TryGetValue(k, out var l)) buckets[k] = l = new List<int>(); l.Add(i); }
        var q = new Queue<(int x, int y)>(); q.Enqueue((a.baseX, a.baseY));
        while (q.Count > 0)
        {
            var p = q.Dequeue(); var bk = B(p.x, p.y);
            for (int gx = -1; gx <= 1; gx++)
                for (int gy = -1; gy <= 1; gy++)
                {
                    if (!buckets.TryGetValue((bk.Item1 + gx, bk.Item2 + gy), out var l)) continue;
                    foreach (int i in l)
                    {
                        if (linked[i] || Math.Max(Math.Abs(tx[i] - p.x), Math.Abs(ty[i] - p.y)) > Link) continue;
                        linked[i] = true; q.Enqueue((tx[i], ty[i]));
                    }
                }
        }
        var objDone = new HashSet<int>();
        for (int i = 0; i < T; i++)
        {
            if (!linked[i]) continue;
            e.Linked.Add((tx[i], ty[i]));
            if (tk[i] == 1 && objDone.Add(tobj[i])) e.LinkedStrong.Add((tx[i], ty[i]));
            else if (tk[i] == 0) e.LinkedFloor.Add((tx[i], ty[i]));
        }

        // E: the squares, clamped to the window
        void Square(int cx, int cy, int half)
        {
            int x0 = Math.Max(a.loX, cx - half), x1 = Math.Min(a.loX + n - 1, cx + half), y0 = Math.Max(a.loY, cy - half), y1 = Math.Min(a.loY + n - 1, cy + half);
            for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) e.InE[I(x, y)] = true;
        }
        Square(a.baseX, a.baseY, Seed);
        foreach (var t in e.Linked) Square(t.x, t.y, Margin);

        // the holes: an open stretch outside E, next to E, every tile of which has E to its left, right, up and down (through walls)
        var rowMin = new int[n]; var rowMax = new int[n]; var colMin = new int[n]; var colMax = new int[n];
        for (int k = 0; k < n; k++) { rowMin[k] = colMin[k] = int.MaxValue; rowMax[k] = colMax[k] = int.MinValue; }
        for (int i = 0; i < all; i++) if (e.InE[i]) { int cx = i % n, cy = i / n; rowMin[cy] = Math.Min(rowMin[cy], cx); rowMax[cy] = Math.Max(rowMax[cy], cx); colMin[cx] = Math.Min(colMin[cx], cy); colMax[cx] = Math.Max(colMax[cx], cy); }
        bool Surrounded(int si) { int sx = si % n, sy = si / n; return rowMin[sy] < sx && sx < rowMax[sy] && colMin[sx] < sy && sy < colMax[sx]; }
        var seen = new bool[all]; var fill = new List<int>();
        for (int s0 = 0; s0 < all; s0++)
        {
            if (seen[s0] || e.InE[s0] || !AIBaseAreaMap.IsOpen(C(s0))) continue;
            var comp = new List<int>(); bool ok = true, touch = false; var cq = new Queue<int>(); cq.Enqueue(s0); seen[s0] = true;
            while (cq.Count > 0)
            {
                int i = cq.Dequeue(); comp.Add(i);
                if (ok && !Surrounded(i)) ok = false;
                int x = i % n, y = i / n;
                for (int k = 0; k < 4; k++)
                {
                    int xx = x + Dx[k], yy = y + Dy[k];
                    if (xx < 0 || yy < 0 || xx >= n || yy >= n) { ok = false; continue; }
                    int j = yy * n + xx;
                    if (e.InE[j]) { touch = true; continue; }
                    if (seen[j] || !AIBaseAreaMap.IsOpen(C(j))) continue;
                    seen[j] = true; cq.Enqueue(j);
                }
            }
            if (ok && touch) fill.AddRange(comp);
        }
        foreach (int i in fill) e.InE[i] = true;
        e.Holes = fill.Count;

        // the ring and E's box
        e.X0 = e.Y0 = int.MaxValue; e.X1 = e.Y1 = int.MinValue;
        for (int i = 0; i < all; i++)
        {
            int x = a.loX + i % n, y = a.loY + i / n;
            if (e.InE[i]) { e.X0 = Math.Min(e.X0, x); e.X1 = Math.Max(e.X1, x); e.Y0 = Math.Min(e.Y0, y); e.Y1 = Math.Max(e.Y1, y); }
            else if (AIBaseAreaMap.IsOpen(C(i))) e.Ring.Add(i);
        }

        // the necks (window coords 0..n-1, y up)
        bool O(int ox, int oy) { if (ox < 0 || oy < 0 || ox >= n || oy >= n) return false; int oi = oy * n + ox; return e.InE[oi] && AIBaseAreaMap.IsOpen(C(oi)) && (gaps == null || !gaps.Contains(oi)); }
        bool W(int wx, int wy)
        {
            if (wx < 0 || wy < 0 || wx >= n || wy >= n) return true;
            int wi = wy * n + wx;
            if (O(wx, wy)) return false;
            return !e.InE[wi] || gaps != null && gaps.Contains(wi) || AIBaseAreaMap.GapEnd(C(wi));
        }
        var cand = new HashSet<int>();
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; )
            {
                if (!O(x, y)) { x++; continue; }
                int x1 = x; while (O(x1 + 1, y)) x1++;
                if (x1 - x + 1 <= AIBaseAreaMap.GapMax && W(x - 1, y) && W(x1 + 1, y) && (W(x - 2, y) || W(x1 + 2, y))) for (int k = x; k <= x1; k++) cand.Add(y * n + k);
                x = x1 + 1;
            }
        for (int x = 0; x < n; x++)
            for (int y = 0; y < n; )
            {
                if (!O(x, y)) { y++; continue; }
                int y1 = y; while (O(x, y1 + 1)) y1++;
                if (y1 - y + 1 <= AIBaseAreaMap.GapMax && W(x, y - 1) && W(x, y1 + 1) && (W(x, y - 2) || W(x, y1 + 2))) for (int k = y; k <= y1; k++) cand.Add(k * n + x);
                y = y1 + 1;
            }
        // the base point's group stays open
        if (a.In(a.baseX, a.baseY)) OpenGroup(cand, I(a.baseX, a.baseY), n);
        Filter(cand, n, ci => O(ci % n, ci / n), ci => e.Ring.Contains(ci));
        foreach (int i in cand) e.Necks.Add(i);

        // wider
        int Edge(int ex, int ey) => Math.Min(Math.Min(ex - a.loX, a.loX + n - 1 - ex), Math.Min(ey - a.loY, a.loY + n - 1 - ey));
        int win = a.Radius;
        if (Seed >= win) { e.Wider = true; e.WiderWhy = $"기지점 둘레 {Seed}칸이 창(반경 {win}) 끝에 닿음"; }
        else
        {
            int near = Edge(a.baseX, a.baseY);
            foreach (var t in e.Linked) near = Math.Min(near, Edge(t.x, t.y));
            if (near <= WiderMargin) { e.Wider = true; e.WiderWhy = $"이은 사람 흔적이 창(반경 {win}) 끝 {near}칸 안"; }
        }
        return e;
    }

    // a group of candidate tiles (4-connected) taken out of the set
    static void OpenGroup(HashSet<int> cand, int start, int n)
    {
        if (!cand.Remove(start)) return;
        var q = new Queue<int>(); q.Enqueue(start);
        while (q.Count > 0)
        {
            int i = q.Dequeue(), x = i % n, y = i / n;
            for (int k = 0; k < 4; k++)
            {
                int xx = x + Dx[k], yy = y + Dy[k];
                if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                int j = yy * n + xx;
                if (cand.Remove(j)) q.Enqueue(j);
            }
        }
    }

    // a cut only where it cuts: the regions of open (with the candidates closed) a candidate group touches — outside(i) counts as one
    // region of no end; a group touching fewer than 2 is opened (all such at once, then counted again); else of the groups whose
    // smallest side (a region but the largest) is under NeckSideMin, one is opened (the smallest such side, then the smallest largest
    // side) and the regions are counted again — NeckPassMax rounds at most (then every failing group is opened)
    static void Filter(HashSet<int> cand, int n, Func<int, bool> open, Func<int, bool> outside)
    {
        int all = n * n; var comp = new int[all];
        for (int pass = 0; cand.Count > 0; pass++)
        {
            for (int i = 0; i < all; i++) comp[i] = -1;
            var size = new List<int>(); var qq = new Queue<int>();
            for (int s0 = 0; s0 < all; s0++)
            {
                if (comp[s0] >= 0 || cand.Contains(s0) || !open(s0)) continue;
                int id = size.Count, cnt = 0; comp[s0] = id; qq.Enqueue(s0);
                while (qq.Count > 0)
                {
                    int i = qq.Dequeue(); cnt++; int x = i % n, y = i / n;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int j = yy * n + xx;
                        if (comp[j] >= 0 || cand.Contains(j) || !open(j)) continue;
                        comp[j] = id; qq.Enqueue(j);
                    }
                }
                size.Add(cnt);
            }
            var seenG = new HashSet<int>(); var noCut = new List<int>(); var fail = new List<(List<int> group, long small, long big)>();
            foreach (int g0 in cand)
            {
                if (seenG.Contains(g0)) continue;
                var group = new List<int>(); var touch = new HashSet<int>(); seenG.Add(g0); qq.Enqueue(g0);
                while (qq.Count > 0)
                {
                    int i = qq.Dequeue(); group.Add(i); int x = i % n, y = i / n;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + Dx[k], yy = y + Dy[k];
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int j = yy * n + xx;
                        if (cand.Contains(j)) { if (seenG.Add(j)) qq.Enqueue(j); }
                        else if (comp[j] >= 0) touch.Add(comp[j]);
                        else if (outside(j)) touch.Add(-1);
                    }
                }
                if (touch.Count < 2) { noCut.AddRange(group); continue; }
                long Sz(int zc) => zc < 0 ? long.MaxValue : size[zc];
                int big = int.MinValue; foreach (int c in touch) if (big == int.MinValue || Sz(c) > Sz(big)) big = c;
                long small = long.MaxValue; foreach (int c in touch) if (c != big) small = Math.Min(small, Sz(c));
                if (small < NeckSideMin) fail.Add((group, small, Sz(big)));
            }
            if (noCut.Count > 0) { foreach (int i in noCut) cand.Remove(i); continue; }
            if (fail.Count == 0) break;
            if (pass >= NeckPassMax) { foreach (var f in fail) foreach (int i in f.group) cand.Remove(i); break; }
            var pick = fail[0];
            foreach (var f in fail) if (f.small < pick.small || f.small == pick.small && f.big < pick.big) pick = f;
            foreach (int i in pick.group) cand.Remove(i);
        }
    }
}
