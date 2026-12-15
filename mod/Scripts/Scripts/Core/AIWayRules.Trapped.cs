using System;

public enum TrappedKind : byte
{
    No = 0,
    Yes = 1,
    Unknown = 2,
}

public enum TrappedReason : byte
{
    None = 0,
    Enclosed = 1,
    UnseenGround = 2,
    WindowEdge = 3,
    Unavailable = 4,
}

public readonly struct TrappedVerdict
{
    public readonly TrappedKind Status;
    public readonly TrappedReason Reason;
    public readonly int ReachedCells;

    public bool IsTrapped => Status == TrappedKind.Yes;
    public bool IsUnknown => Status == TrappedKind.Unknown;
    public bool HitEdge => Reason == TrappedReason.WindowEdge;
    public bool Judged => Reason != TrappedReason.None;

    public TrappedVerdict(TrappedKind status, TrappedReason reason, int reachedCells = 0)
    {
        Status = status;
        Reason = reason;
        ReachedCells = reachedCells;
    }

    public static TrappedVerdict Unavailable => new TrappedVerdict(TrappedKind.Unknown, TrappedReason.Unavailable);
}

public readonly struct EscapeCellInput
{
    public readonly bool Door, WalkableNow, Root;
    public readonly int Hits;
    public readonly bool Seen, ObjectBlocked, CritterOnly, BreakableObject;

    public EscapeCellInput(
        bool door, bool walkableNow, bool root, int hits,
        bool seen, bool objectBlocked, bool critterOnly, bool breakableObject)
    {
        Door = door;
        WalkableNow = walkableNow;
        Root = root;
        Hits = hits;
        Seen = seen;
        ObjectBlocked = objectBlocked;
        CritterOnly = critterOnly;
        BreakableObject = breakableObject;
    }
}

public static partial class AIWayRules
{
    public const int TrappedRadius = AIWindowLeg.Radius;

    [ThreadStatic] static int[] _trMark, _trQueue;
    [ThreadStatic] static int _trStamp;
    [ThreadStatic] static bool _trBusy;

    // Classifies whether a blocked cell on the observed map can be crossed when checking for a way out.
    public static bool CanPassOnEscape(bool door, bool wall, bool walkable, bool root, int hits, bool protectedWall)
        => door || (!wall ? walkable || root : hits > 0 && !protectedWall);

    // Classifies whether a non-wall cell can be crossed during escape BFS.
    public static bool CanPassNonWallOnEscape(in EscapeCellInput c)
    {
        if (c.Door) return true;
        if (c.Root) return c.Hits > 0;
        if (!c.WalkableNow) return false;
        if (c.Seen)
        {
            if (!c.ObjectBlocked || c.CritterOnly) return true;
            return c.BreakableObject && c.Hits > 0;
        }
        return true;
    }

    // Evaluates whether the body at lk.At is enclosed within the decision window radius without crossing protected walls.
    public static TrappedVerdict Trapped(
        AIExploreJudge.Look lk,
        Func<(int x, int y), bool> pass,
        int radius = TrappedRadius,
        Func<(int x, int y), bool> blockedWalk = null)
    {
        if (lk == null || _trBusy) return TrappedVerdict.Unavailable;
        _trBusy = true;
        try { return TrappedRun(lk, pass, radius, blockedWalk); }
        finally { _trBusy = false; }
    }

    static TrappedVerdict TrappedRun(
        AIExploreJudge.Look lk,
        Func<(int x, int y), bool> pass,
        int radius,
        Func<(int x, int y), bool> blockedWalk)
    {
        int w = lk.W, n = w * w;
        if (_trMark == null || _trMark.Length < n) { _trMark = new int[n]; _trQueue = new int[n]; _trStamp = 0; }
        if (_trStamp > int.MaxValue - 4) { Array.Clear(_trMark, 0, _trMark.Length); _trStamp = 0; }
        _trStamp += 2;
        int seen = _trStamp, shut = _trStamp + 1;
        int sx = lk.At.X - lk.Ox, sy = lk.At.Y - lk.Oy;
        if (sx < 0 || sy < 0 || sx >= w || sy >= w) return TrappedVerdict.Unavailable;
        int r = radius > 0 ? radius : TrappedRadius;
        int head = 0, tail = 0, s0 = sy * w + sx;
        _trMark[s0] = seen;
        _trQueue[tail++] = s0;
        int reached = 1;
        bool hitEdge = false;
        while (head < tail)
        {
            int i = _trQueue[head++], x = i % w, y = i / w;
            for (int d = 0; d < 4; d++)
            {
                int nx = x + (d == 0 ? 1 : d == 1 ? -1 : 0);
                int ny = y + (d == 2 ? 1 : d == 3 ? -1 : 0);
                int gx = lk.Ox + nx, gy = lk.Oy + ny;
                if (nx < 0 || ny < 0 || nx >= w || ny >= w || Math.Abs(gx - lk.At.X) > r || Math.Abs(gy - lk.At.Y) > r)
                {
                    hitEdge = true;
                    continue;
                }
                int ni = ny * w + nx;
                if (_trMark[ni] == seen || _trMark[ni] == shut) continue;
                int s = lk.State(new AITravelRules.Cell(gx, gy));
                if (s < 0) return new TrappedVerdict(TrappedKind.No, TrappedReason.UnseenGround, reached);
                if (s == 1 && blockedWalk != null && blockedWalk((gx, gy))) { _trMark[ni] = shut; continue; }
                if (s == 0 && (pass == null || !pass((gx, gy)))) { _trMark[ni] = shut; continue; }
                _trMark[ni] = seen;
                _trQueue[tail++] = ni;
                reached++;
            }
        }
        return hitEdge
            ? new TrappedVerdict(TrappedKind.Unknown, TrappedReason.WindowEdge, reached)
            : new TrappedVerdict(TrappedKind.Yes, TrappedReason.Enclosed, reached);
    }

    public static string TrappedWord(in TrappedVerdict v)
    {
        if (v.Status == TrappedKind.Yes) return "yes";
        if (v.Status == TrappedKind.No) return "no";
        return v.Reason == TrappedReason.WindowEdge ? "unknown(window-edge)" : "unknown(unavailable)";
    }
}
