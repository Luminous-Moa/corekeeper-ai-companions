// AIBaseRetreat — the retreat point picked on the base range (S4, AIBaseInside hands the inputs over): a pure choice, no Unity.
//   Pick  the retreat point of a member, by its mode now:
//           Outside       outside the range → the inside tile reached with the fewest steps in the reach window (none reached →
//                         the first standable tile of BySeed)
//           InsideToBase  inside, the base point inside the range and reached in the window or out of the window → the reached
//                         inside tile of the window nearest the base point
//           InsidePart    inside, the base point out of the range or in the window but not reached (a part apart) → the reached
//                         inside tile of the window with the fewest steps
//           Ring          no range → BasePoint + (0,-2) when standable, else the ring tile (Chebyshev 2) nearest the member
//         The last point is kept while it was picked in the same mode, still holds (standable, reached; out of the window:
//         kept outside / in the ring mode, not inside) and is not reached yet (ArriveSteps); outside it gives way to a reached
//         inside tile more than SwitchSteps steps nearer.
//   Far   the point that does not depend on where the member stands (the home distance map's far origin): with a range the first
//         standable tile of BySeed; without, BasePoint + (0,-2) when standable, else the ring in a fixed order.
using System;
using System.Collections.Generic;

public enum RetreatMode { Ring, Outside, InsideToBase, InsidePart }

public sealed class RetreatInput
{
    public BaseShape Shape;                              // the base range as a shape (inside tiles); null: no range
    public (int x, int y) BasePoint;
    public Func<(int x, int y), bool> Stand;             // inside tiles: walkable, not the spawn pad, not a door
    public Func<(int x, int y), bool> RingStand;         // ring tiles (no range): walkable
    public ReachMap M;                                   // the member's reach window; null: not known
    public (int x, int y) Me;                            // the tile the member stands on
    public Func<List<(int x, int y)>> BySeed;            // the range's inside tiles nearest the base point first (made when asked)
    public (int x, int y)? Last;                         // the member's last retreat point
    public RetreatMode LastMode;                         // ... and the mode it was picked in
}

public static class AIBaseRetreat
{
    public const int ArriveSteps = 2;    // a last point this near (walk steps) is reached: picked again
    public const int SwitchSteps = 4;    // outside: a kept point gives way to a reached inside tile more than this many steps nearer
    public const string LabelInside = "기지 안쪽", LabelBasePoint = "기지 안쪽(기지 지점 쪽)", LabelCore = "코어 스폰 받침 옆", LabelRing = "기지 지점 옆";

    // steps from the member to t in the reach window (open, else through a door), -1 unreached or out of the window
    static int Steps(ReachMap m, int x, int y, out EnemyReach how)
    {
        how = new EnemyReach { kind = ReachKind.None, steps = -1 };
        if (m == null || !m.g.In(x, y)) return -1;
        int i = m.g.Idx(x, y);
        if (m.open[i] >= 0) { how = new EnemyReach { kind = ReachKind.Open, steps = m.open[i] }; return m.open[i]; }
        if (m.door[i] >= 0 && m.via[i] >= 0) { how = new EnemyReach { kind = ReachKind.Door, steps = m.door[i], door = (m.g.loX + m.via[i] / m.g.n, m.g.loY + m.via[i] % m.g.n) }; return m.door[i]; }
        if (m.maybe[i]) how = new EnemyReach { kind = ReachKind.Unseen, steps = -1 };
        return -1;
    }

    static long D2((int x, int y) a, (int x, int y) b) => (long)(a.x - b.x) * (a.x - b.x) + (long)(a.y - b.y) * (a.y - b.y);
    static bool OnRing((int x, int y) t, (int x, int y) c) => Math.Max(Math.Abs(t.x - c.x), Math.Abs(t.y - c.y)) == 2;
    static bool Before((int x, int y) a, (int x, int y) b) => a.x < b.x || a.x == b.x && a.y < b.y;

    /// <summary>The member's mode now (the rule its point is picked by).</summary>
    public static RetreatMode ModeOf(RetreatInput i)
    {
        var s = i.Shape;
        if (s == null) return RetreatMode.Ring;
        if (!s.Inside(i.Me.x, i.Me.y)) return RetreatMode.Outside;
        return TowardBase(i) ? RetreatMode.InsideToBase : RetreatMode.InsidePart;
    }

    // inside: toward the base point when it is inside the range and either reached in the window (any inside tile within 2 of it:
    // the base point itself may be no stand — the core, the pad) or out of the window altogether (not known: the user's rule
    // "inside, toward the base point" holds); a base point in the window that is not reached is a part apart
    static bool TowardBase(RetreatInput i)
    {
        var b = i.BasePoint; var s = i.Shape; var m = i.M;
        if (!s.Inside(b.x, b.y)) return false;
        bool anyInWindow = false;
        for (int dx = -2; dx <= 2; dx++)
            for (int dy = -2; dy <= 2; dy++)
            {
                int x = b.x + dx, y = b.y + dy;
                if (!s.Inside(x, y) || m == null || !m.g.In(x, y)) continue;
                anyInWindow = true;
                if (Steps(m, x, y, out _) >= 0) return true;
            }
        return !anyInWindow;
    }

    static string LabelOf(RetreatMode mode, (int x, int y) bp) =>
        mode == RetreatMode.Ring ? (bp.x == 0 && bp.y == 0 ? LabelCore : LabelRing) : mode == RetreatMode.InsideToBase ? LabelBasePoint : LabelInside;

    public static (int x, int y) Pick(RetreatInput i, out EnemyReach how, out string label, out RetreatMode mode)
    {
        var s = i.Shape; var m = i.M;
        mode = ModeOf(i);
        label = LabelOf(mode, i.BasePoint);
        // the last point while it was picked in this mode and still holds, and is not reached yet (more than ArriveSteps away:
        // a point reached is picked again — the same tile when it is still the best, the next one on toward the base point)
        bool keep = false; int lastSteps = -1; EnemyReach lastHow = default;
        if (i.Last.HasValue && i.LastMode == mode)
        {
            var l = i.Last.Value;
            bool kind = mode == RetreatMode.Ring ? (l == (i.BasePoint.x, i.BasePoint.y - 2) || OnRing(l, i.BasePoint)) && i.RingStand(l) : s.Inside(l.x, l.y) && i.Stand(l);
            if (kind)
            {
                bool inWin = m != null && m.g.In(l.x, l.y);
                lastSteps = Steps(m, l.x, l.y, out lastHow);
                bool inside = mode == RetreatMode.InsideToBase || mode == RetreatMode.InsidePart;
                keep = (lastSteps >= 0 || !inWin && !inside) && !(lastSteps >= 0 && lastSteps <= ArriveSteps);
            }
        }
        if (keep && mode != RetreatMode.Outside) { how = lastHow; return i.Last.Value; }
        if (mode == RetreatMode.Ring) return Ring(i, out how);
        // the reached inside tiles of the window: the nearest to the base point (InsideToBase), else the fewest steps
        bool toBase = mode == RetreatMode.InsideToBase;
        (int x, int y)? best = null; long bk = long.MaxValue; EnemyReach bh = default;
        if (m != null)
            for (int x = m.g.loX; x < m.g.loX + m.g.n; x++)
                for (int y = m.g.loY; y < m.g.loY + m.g.n; y++)
                {
                    if (!s.Inside(x, y) || !i.Stand((x, y))) continue;
                    int st = Steps(m, x, y, out var h);
                    if (st < 0) continue;
                    long key = toBase ? D2((x, y), i.BasePoint) : st;
                    if (key < bk || key == bk && Before((x, y), best.Value)) { bk = key; best = (x, y); bh = h; }
                }
        // outside: the kept point gives way only to a reached tile more than SwitchSteps steps nearer (a last point out of the
        // window: to any reached tile of the window)
        if (keep && (!best.HasValue || lastSteps >= 0 && bk >= lastSteps - SwitchSteps)) { how = lastHow; return i.Last.Value; }
        if (best.HasValue) { how = bh; return best.Value; }
        if (mode != RetreatMode.Outside) { how = new EnemyReach { kind = ReachKind.Open, steps = 0 }; return i.Me; }   // the window shut round the member
        var bySeed = i.BySeed?.Invoke();
        if (bySeed != null)
            foreach (var t in bySeed)
                if (i.Stand(t)) { Steps(m, t.x, t.y, out how); return t; }
        label = LabelOf(RetreatMode.Ring, i.BasePoint);
        return Ring(i, out how);
    }

    // no range: BasePoint + (0,-2) when standable, else the ring tile (Chebyshev 2 round the base point) nearest the member
    static (int x, int y) Ring(RetreatInput i, out EnemyReach how)
    {
        var b = i.BasePoint;
        (int x, int y) best = (b.x, b.y - 2); double bd = i.RingStand(best) ? -1 : double.MaxValue;
        for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
            {
                if (Math.Max(Math.Abs(x), Math.Abs(y)) != 2) continue;
                var t = (b.x + x, b.y + y);
                if (!i.RingStand(t)) continue;
                double d = Math.Sqrt(D2(t, i.Me));
                if (d < bd) { bd = d; best = t; }
            }
        how = new EnemyReach { kind = ReachKind.None, steps = -1 };
        if (i.M != null && i.M.g.In(best.x, best.y)) how = AIBaseGuard.ReachOf(i.M, best);
        return best;
    }

    // the far origin: with a range the first standable BySeed tile; without, BasePoint + (0,-2) when standable, else the ring in a
    // fixed order, else BasePoint + (0,-2)
    public static (int x, int y) Far(BaseShape shape, (int x, int y) basePoint, Func<List<(int x, int y)>> bySeed, Func<(int x, int y), bool> stand, Func<(int x, int y), bool> ringStand)
    {
        var l = shape != null ? bySeed?.Invoke() : null;
        if (l != null) foreach (var t in l) if (stand(t)) return t;
        var b = basePoint;
        if (ringStand((b.x, b.y - 2))) return (b.x, b.y - 2);
        for (int x = -2; x <= 2; x++)
            for (int y = -2; y <= 2; y++)
                if (Math.Max(Math.Abs(x), Math.Abs(y)) == 2 && ringStand((b.x + x, b.y + y))) return (b.x + x, b.y + y);
        return (b.x, b.y - 2);
    }

    // the inside tiles of a shape, nearest the base point first (ties: x, then y)
    public static List<(int x, int y)> BySeed(BaseShape s, (int x, int y) basePoint)
    {
        var l = new List<(int x, int y)>(s.inside.Count);
        foreach (var key in s.inside) l.Add(((int)(key >> 32), (int)(uint)key));
        l.Sort((a, b) => { int c = D2(a, basePoint).CompareTo(D2(b, basePoint)); return c != 0 ? c : a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y); });
        return l;
    }
}
