// Safe spacing for retreat and hazard steps, plus heading facts for running walks.
using System;
using System.Collections.Generic;

public struct KeepAwayFoe
{
    public float x, y;   // the enemy's position (tiles)
    public float r;      // its attack zone radius (AIKeepAwayPick.ZoneRadius)
    public bool attacking; // true when winding up, striking, jumping, or charging
    public KeepAwayFoe(float x, float y, float r, bool attacking = false) { this.x = x; this.y = y; this.r = r; this.attacking = attacking; }
}

public static class AIKeepAwayPick
{
    public const int MaxSteps = 7;            // the BFS reach of the old pick (KeepAwaySkill.PickTile)
    public const float BodyMargin = 0.5f;     // the walking body's own half width past the enemy's reach
    public const float DefaultReach = 1.5f;   // an enemy whose reach is not known (Caveling's melee range is 1.5)
    public const float MinGain = 0.5f;        // the old rule: a tile that gets the nearest enemy less than this farther is no keep-away

    // The zone a walk must not enter: the melee / jump start range when known, a touch radius, else the default; clamped so a
    // long-range shooter does not close the whole map (its shots are not walked into, they are aimed).
    public static float ZoneRadius(bool meleeLike, float range, float touchRadius)
    {
        float r = DefaultReach;
        if (meleeLike && range > 0f) r = range;
        if (touchRadius > r) r = touchRadius;
        return Math.Min(3f, Math.Max(1f, r)) + BodyMargin;
    }

    public static bool InZone(int x, int y, IList<KeepAwayFoe> foes)
    {
        if (foes == null) return false;
        for (int i = 0; i < foes.Count; i++)
        {
            var f = foes[i];
            float dx = x - f.x, dy = y - f.y;
            if (dx * dx + dy * dy < f.r * f.r) return true;
        }
        return false;
    }

    static float Nearest(float x, float y, IList<KeepAwayFoe> foes)
    {
        float near = float.MaxValue;
        if (foes != null)
            for (int i = 0; i < foes.Count; i++)
            {
                var f = foes[i];
                float dx = x - f.x, dy = y - f.y;
                near = Math.Min(near, (float)Math.Sqrt(dx * dx + dy * dy));
            }
        return near;
    }

    // The tiles a walk from `start` reaches within maxSteps over open tiles without entering a foe zone (the start tile itself
    // always counts, the AI may stand in one) -> steps.
    public static Dictionary<(int x, int y), int> Reachable((int x, int y) start, Func<int, int, bool> open, IList<KeepAwayFoe> foes, int maxSteps = MaxSteps)
        => Reachable(start, open, foes, out _, maxSteps);
    // ... with each tile's BFS parent (the walk the body follows, review fix 4)
    public static Dictionary<(int x, int y), int> Reachable((int x, int y) start, Func<int, int, bool> open, IList<KeepAwayFoe> foes,
        out Dictionary<(int x, int y), (int x, int y)> parent, int maxSteps = MaxSteps)
    {
        var dist = new Dictionary<(int x, int y), int> { [start] = 0 };
        parent = new Dictionary<(int x, int y), (int x, int y)>();
        var q = new Queue<(int x, int y)>(); q.Enqueue(start);
        var dirs = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
        while (q.Count > 0)
        {
            var p = q.Dequeue();
            if (dist[p] >= maxSteps) continue;
            foreach (var (dx, dy) in dirs)
            {
                var n = (p.x + dx, p.y + dy);
                if (dist.ContainsKey(n) || !open(n.Item1, n.Item2) || InZone(n.Item1, n.Item2, foes)) continue;
                dist[n] = dist[p] + 1;
                parent[n] = p;
                q.Enqueue(n);
            }
        }
        return dist;
    }

    // The BFS walk start -> to (start first), null when `to` is not in `parent`'s tree or a cycle is encountered.
    public static List<(int x, int y)> PathTo((int x, int y) start, (int x, int y) to, Dictionary<(int x, int y), (int x, int y)> parent)
    {
        var l = new List<(int x, int y)>();
        var c = to;
        int maxLen = parent != null ? parent.Count + 1 : 0;
        while (!c.Equals(start))
        {
            if (l.Count > maxLen) return null;
            l.Add(c);
            if (parent == null || !parent.TryGetValue(c, out c)) return null;
        }
        l.Add(start); l.Reverse();
        return l;
    }

    // Review fix 4: whether the rest of a walk (tiles after index `from`) enters a foe zone now (an enemy came onto the way).
    public static bool PathCrossesZone(IList<(int x, int y)> path, int from, IList<KeepAwayFoe> foes)
    {
        if (path == null) return false;
        for (int i = Math.Max(1, from); i < path.Count; i++) if (InZone(path[i].x, path[i].y, foes)) return true;
        return false;
    }

    // The keep-away tile: the old score (far from every enemy up to minDist + 1, short walk preferred) over the reachable
    // tiles only. `offered`: the tile the option named — kept when it is still reachable and still gets the nearest enemy
    // MinGain farther. gain = how much farther the nearest enemy would be than it is now. False: no such tile.
    public static bool Pick((int x, int y) start, float meX, float meY, Func<int, int, bool> open, IList<KeepAwayFoe> foes, float minDist,
        out (int x, int y) to, out float gain, (int x, int y)? offered = null)
        => Pick(start, meX, meY, open, foes, minDist, out to, out gain, out _, offered);
    // ... with the zone-free BFS walk to the tile (start first) the body follows
    public static bool Pick((int x, int y) start, float meX, float meY, Func<int, int, bool> open, IList<KeepAwayFoe> foes, float minDist,
        out (int x, int y) to, out float gain, out List<(int x, int y)> path, (int x, int y)? offered = null)
    {
        to = start; gain = 0f; path = null;
        if (foes == null || foes.Count == 0) return false;
        float nearNow = Nearest(meX, meY, foes);
        var reach = Reachable(start, open, foes, out var parent);
        if (offered.HasValue && reach.ContainsKey(offered.Value))
        {
            float g = Nearest(offered.Value.x, offered.Value.y, foes) - nearNow;
            if (g > MinGain) { to = offered.Value; gain = g; path = PathTo(start, to, parent); return true; }
        }
        float best = float.MinValue, bestNear = 0f; bool ok = false;
        foreach (var kv in reach)
        {
            float near = Nearest(kv.Key.x, kv.Key.y, foes);
            float score = Math.Min(near, minDist + 1f) - 0.1f * kv.Value;
            if (score > best) { best = score; bestNear = near; to = kv.Key; ok = true; }
        }
        gain = ok ? bestNear - nearNow : 0f;
        if (ok && gain > MinGain) { path = PathTo(start, to, parent); return true; }
        return false;
    }

    // The next tile the body walks to along `path` from index `idx` (a short hop of `ahead` tiles; the end at most).
    public static int NextWaypoint(int count, int idx, int ahead = 2) => Math.Min(count - 1, idx + ahead);
    // Re-review 1: the hop the body walks to now — the current one until it is reached (the way index got to it), only then
    // the next (a new hop starts a new navigator: ObserveView, a known-tiles copy, an A* plan; once per tile was ~0.18 s).
    public static int HopFor(int count, int wayIdx, int hop) => hop >= 0 && hop < count && hop > wayIdx ? hop : NextWaypoint(count, wayIdx);

    public const string NoTileReason = "더 멀어질 열린 칸 없음(적 옆을 지나야 닿는 칸은 뺌)";
}

public static class AIHeading
{
    // Direction relative to the nearby enemies at the time of observation.
    public static string DirName(float vx, float vy) => Math.Abs(vx) >= Math.Abs(vy) ? (vx >= 0 ? "동" : "서") : (vy >= 0 ? "북" : "남");
    public static string Toward(float meX, float meY, float toX, float toY, IList<(float x, float y)> fight)
    {
        if (fight == null || fight.Count == 0) return "";
        float mvx = toX - meX, mvy = toY - meY, lm = (float)Math.Sqrt(mvx * mvx + mvy * mvy);
        if (lm < 0.5f) return "";
        float cx = 0f, cy = 0f;
        foreach (var e in fight) { cx += e.x; cy += e.y; }
        float cex = cx / fight.Count - meX, cey = cy / fight.Count - meY, lc = (float)Math.Sqrt(cex * cex + cey * cey);
        // enemies on more than one side (centroid close to the AI while they are not): no single "their side"
        float spread = 0f;
        foreach (var e in fight) spread = Math.Max(spread, (float)Math.Sqrt((e.x - meX) * (e.x - meX) + (e.y - meY) * (e.y - meY)));
        if (fight.Count >= 2 && lc < 0.35f * spread) return $" 가는 쪽: {DirName(mvx, mvy)}쪽(적들이 여러 쪽에 있음).";
        float cos = lc < 1e-6f ? 0f : (mvx * cex + mvy * cey) / (lm * lc);
        string who = fight.Count == 1 ? $"적({DirName(cex, cey)}쪽)" : $"적 {fight.Count}마리(대부분 {DirName(cex, cey)}쪽)";
        int side = Side(cos);
        return side > 0 ? $" 가는 쪽: {who} 쪽으로 감." : side < 0 ? $" 가는 쪽: {who} 반대쪽으로 감." : $" 가는 쪽: {who}의 옆쪽({DirName(mvx, mvy)}쪽).";
    }
    public const int HeadAt = 4;   // The fifth point of a walk, excluding its starting tile.
    // Within 60 degrees of straight toward or away from the group.
    public static int Side(float cos) => cos > 0.5f ? 1 : cos < -0.5f ? -1 : 0;
}
