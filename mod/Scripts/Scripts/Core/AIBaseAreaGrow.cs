// AIBaseAreaGrow — the base range grown at once over tiles dug open next to it (no judgement): the marked tiles (AIBaseAreaGrowMarks)
// counted on the judged map (map version 3). Unity-free: core-tests BASEAREAGROW. The game side (AIBaseArea.GrowFrame) asks
// Unusable / Count / DoorWindow / DoorTiles / SwitchOn here and puts a piece in with Pin (by "grow").
//   a tile a piece takes   in the enclosure (InE) and the judged window, not in the range, not skipped (a drop, an open dig job), open
//                          now, and closed when judged (a wall, lava) — or a small open place of the judged map (no zone, no gap,
//                          neck or ring)
//   another place          a zone, a gap or a neck of the judged map not in the range, open now
//   stop                   closed now (a wall, a door 'D' — live passes the doors — or '?'), a door or '?' when judged, the window's
//                          end, the enclosure (its outside open now counted as ring)
//   put in                 a piece that touches the range (a range tile open now: not a door or a wall there now), reaches no other place and is MaxTiles at most; the others are left to
//                          the watch (they are not put in here)
using System;
using System.Collections.Generic;
using System.IO;

public sealed class GrowResult
{
    public readonly List<(int x, int y)> Add = new List<(int x, int y)>();      // the tiles to put in (the pieces in order)
    public readonly List<(int x, int y)> Closed = new List<(int x, int y)>();   // marks in the window still closed now
    public readonly List<string> Rejected = new List<string>();                 // a piece not put in: its size, where and why
    public int Seeds, Pieces, Ring;
}

public static class AIBaseAreaGrow
{
    public const int MaxTiles = 1024;      // a piece bigger than this is not put in (a big cave dug into)
    public const string OffFile = "basearea-grow.off";
    public const string WhyGrowOff = "basearea-grow.off", WhyStopped = "recognition stopped", WhyNoRecord = "no record of the base point",
        WhyDisk = "disk record", WhyNoMap = "no judged map", WhyNoEncl = "judged map with no enclosure", WhyOtherPoint = "judged map of another base point";

    sealed class PathCache { public readonly string Dir, Path; public PathCache(string d, string p) { Dir = d; Path = p; } }
    static PathCache _offCache;
    public static string OffPath(string aiPlayersDir)
    {
        var c = System.Threading.Volatile.Read(ref _offCache);
        if (c != null && string.Equals(c.Dir, aiPlayersDir, StringComparison.Ordinal)) return c.Path;
        string p = Path.Combine(aiPlayersDir, OffFile);
        if (aiPlayersDir != null) System.Threading.Volatile.Write(ref _offCache, new PathCache(aiPlayersDir, p));
        return p;
    }
    /// <summary>The grow switch: on unless basearea-grow.off is there; false when the look throws.</summary>
    public static bool SwitchOn(string aiPlayersDir, Func<string, bool> exists)
    {
        try { return !exists(OffPath(aiPlayersDir)); } catch { return false; }
    }

    /// <summary>
    /// Why a grow round cannot run now (null: it can) — the switch off, the recognition stopped (the marks dropped meanwhile; the
    /// tiles dug then go in with the first mark after it), no record of the base point, a disk record, no judged map, a map with no
    /// enclosure, a map of another base point.
    /// </summary>
    public static string Unusable(bool growOn, bool stopped, AreaRecord rec, AreaMap m)
    {
        if (!growOn) return WhyGrowOff;
        if (stopped) return WhyStopped;
        if (rec == null) return WhyNoRecord;
        if (rec.Disk) return WhyDisk;
        if (m == null) return WhyNoMap;
        if (m.Encl == null) return WhyNoEncl;
        if (m.Input.baseX != rec.X || m.Input.baseY != rec.Y) return WhyOtherPoint;
        return null;
    }

    /// <summary>
    /// The window the doors are looked up in: the enclosure box's middle and its half width, one more (a tile put in reads its 4
    /// neighbours, one of which may be just outside the box).
    /// </summary>
    public static (int x, int y, int r) DoorWindow(AreaEnclose e)
    {
        if (e == null || e.X0 > e.X1 || e.Y0 > e.Y1) return (0, 0, -1);
        int cx = (e.X0 + e.X1) / 2, cy = (e.Y0 + e.Y1) / 2;
        int r = Math.Max(Math.Max(cx - e.X0, e.X1 - cx), Math.Max(cy - e.Y0, e.Y1 - cy));
        return (cx, cy, r + 1);
    }

    /// <summary>A door's tiles as the judged read lays them: its size from its corner (a size below 1 counts 1).</summary>
    public static void DoorTiles(HashSet<(int x, int y)> into, int x, int y, int sizeX, int sizeY, int cornerX, int cornerY)
    {
        if (into == null) return;
        int sx = Math.Max(1, sizeX), sy = Math.Max(1, sizeY);
        for (int dx = 0; dx < sx; dx++) for (int dy = 0; dy < sy; dy++) into.Add((x + cornerX + dx, y + cornerY + dy));
    }

    static readonly int[] Dx = { 1, -1, 0, 0 }, Dy = { 0, 0, 1, -1 };

    /// <summary>
    /// The pieces the marks open: each mark in the window open now and one a piece takes, or a mark in the range (its 4 neighbours),
    /// starts a piece (4 ways); marks still closed are handed back (Closed). live: the tile codes now with the doors 'D'; skip: tiles
    /// never taken (a drop, an open dig job; null: none).
    /// </summary>
    public static GrowResult Count(AreaRange r, AreaMap m, IEnumerable<(int x, int y)> marks, Func<int, int, char> live, Func<int, int, bool> skip, int max = MaxTiles)
    {
        var res = new GrowResult();
        if (r == null || m == null || m.Encl == null || marks == null || live == null) return res;
        var a = m.Input; var e = m.Encl;
        bool InE(int x, int y) => a.In(x, y) && e.InE[m.Idx(x, y)];
        bool Open(int x, int y) => AIBaseAreaMap.IsOpen(live(x, y));
        bool Takes(int x, int y)
        {
            if (!InE(x, y) || r.Inside.Contains((x, y)) || skip != null && skip(x, y) || !Open(x, y)) return false;
            char mc = a.At(x, y);
            if (AIBaseAreaMap.IsWall(mc) || mc == '^') return true;
            return AIBaseAreaMap.IsOpen(mc) && m.zoneOf[m.Idx(x, y)] < 0 && !m.IsGap(x, y) && !m.IsRing(x, y);
        }
        bool Other(int x, int y) => a.In(x, y) && !r.Inside.Contains((x, y)) && (m.ZoneAt(x, y) != null || m.IsGap(x, y)) && Open(x, y);
        bool RingNow(int x, int y) => a.In(x, y) && !e.InE[m.Idx(x, y)] && Open(x, y);

        var seeds = new List<(int x, int y)>(); var marked = new HashSet<(int x, int y)>();
        foreach (var t in marks)
        {
            if (!marked.Add(t) || !a.In(t.x, t.y)) continue;
            if (!Open(t.x, t.y)) { res.Closed.Add(t); continue; }
            if (Takes(t.x, t.y)) { seeds.Add(t); continue; }
            if (!r.Inside.Contains(t)) continue;
            for (int k = 0; k < 4; k++) if (Takes(t.x + Dx[k], t.y + Dy[k])) seeds.Add((t.x + Dx[k], t.y + Dy[k]));
        }
        res.Seeds = seeds.Count;

        var done = new HashSet<(int x, int y)>(); var ring = new HashSet<(int x, int y)>();
        foreach (var s in seeds)
        {
            if (done.Contains(s)) continue;
            var piece = new List<(int x, int y)>(); var q = new Queue<(int x, int y)>();
            done.Add(s); q.Enqueue(s);
            bool touchIn = false; string other = null; int ringHere = 0;
            while (q.Count > 0)
            {
                var c = q.Dequeue(); piece.Add(c);
                for (int k = 0; k < 4; k++)
                {
                    var nb = (x: c.x + Dx[k], y: c.y + Dy[k]);
                    // a range tile counts as touched only when it is open now: a door hung on it, or a wall filled into it, stops it
                    if (r.Inside.Contains(nb)) { if (Open(nb.x, nb.y)) touchIn = true; continue; }
                    if (done.Contains(nb)) continue;
                    if (Takes(nb.x, nb.y)) { done.Add(nb); q.Enqueue(nb); continue; }
                    if (Other(nb.x, nb.y)) { if (other == null) other = m.ZoneAt(nb.x, nb.y)?.id ?? (m.IsNeck(nb.x, nb.y) ? "neck" : "gap"); continue; }
                    if (RingNow(nb.x, nb.y) && ring.Add(nb)) ringHere++;
                }
            }
            res.Pieces++;
            string why = other != null ? "another place " + other : !touchIn ? "not next to the range" : piece.Count > max ? "over " + max : null;
            if (why == null) res.Add.AddRange(piece);
            else res.Rejected.Add($"{piece.Count} tile(s) from ({s.x},{s.y}): {why}{(ringHere > 0 ? $" (ring {ringHere})" : "")}");
        }
        res.Ring = ring.Count;
        return res;
    }
}
