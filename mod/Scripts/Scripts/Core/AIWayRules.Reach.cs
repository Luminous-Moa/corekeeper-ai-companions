using System;
using System.Collections.Generic;

public enum WayReachStep : byte
{
    Block = 0,
    Pass = 1,
    Exit = 2,
    Edge = 3,
}

public readonly struct WayReachStats<TCell>
{
    public readonly int Dequeued;
    public readonly bool HitEdge;
    public readonly bool HitExit;
    public readonly TCell ExitCell;

    public WayReachStats(int dequeued, bool hitEdge, bool hitExit, TCell exitCell)
    {
        Dequeued = dequeued;
        HitEdge = hitEdge;
        HitExit = hitExit;
        ExitCell = exitCell;
    }
}

public readonly struct WayReachResult
{
    public readonly HashSet<(int x, int y)> Reached;
    public readonly Dictionary<(int x, int y), int> Dist;
    public readonly int Dequeued;
    public readonly bool HitEdge;
    public readonly bool HitExit;
    public readonly (int x, int y) ExitCell;

    public WayReachResult(
        HashSet<(int x, int y)> reached,
        Dictionary<(int x, int y), int> dist,
        int dequeued,
        bool hitEdge,
        bool hitExit,
        (int x, int y) exitCell)
    {
        Reached = reached;
        Dist = dist;
        Dequeued = dequeued;
        HitEdge = hitEdge;
        HitExit = hitExit;
        ExitCell = exitCell;
    }
}

public static partial class AIWayRules
{
    public const int DefaultMaxDequeue = 3000;
    private static readonly int[] ReachDx = { 1, -1, 0, 0 };
    private static readonly int[] ReachDy = { 0, 0, 1, -1 };
    private static readonly Func<(int x, int y), int, int, (int x, int y)> TupleOffset = (p, dx, dy) => (p.x + dx, p.y + dy);

    // Core 4-way BFS writing directly into the caller's reached set (and optional dist map).
    public static WayReachStats<TCell> Reach<TCell>(
        TCell start,
        Func<TCell, int, int, TCell> offset,
        Func<TCell, WayReachStep> classify,
        HashSet<TCell> reached,
        Dictionary<TCell, int> dist = null,
        int maxDequeue = DefaultMaxDequeue,
        bool stopOnExit = true,
        bool stopOnEdge = false)
    {
        reached.Clear();
        reached.Add(start);
        if (dist != null)
        {
            dist.Clear();
            dist[start] = 0;
        }
        var q = new Queue<(TCell cell, int d)>();
        q.Enqueue((start, 0));
        int dequeued = 0;
        bool hitEdge = false, hitExit = false;
        TCell exitCell = default;

        while (q.Count > 0)
        {
            if (dequeued >= maxDequeue)
            {
                hitEdge = true;
                break;
            }
            var (cur, cd) = q.Dequeue();
            dequeued++;
            for (int i = 0; i < 4; i++)
            {
                var next = offset(cur, ReachDx[i], ReachDy[i]);
                if (reached.Contains(next)) continue;
                var step = classify(next);
                if (step == WayReachStep.Exit)
                {
                    hitExit = true;
                    exitCell = next;
                    if (stopOnExit)
                        return new WayReachStats<TCell>(dequeued, hitEdge, true, exitCell);
                    continue;
                }
                if (step == WayReachStep.Edge)
                {
                    hitEdge = true;
                    if (stopOnEdge)
                        return new WayReachStats<TCell>(dequeued, true, hitExit, exitCell);
                    continue;
                }
                if (step != WayReachStep.Pass) continue;
                reached.Add(next);
                int nd = cd + 1;
                if (dist != null) dist[next] = nd;
                q.Enqueue((next, nd));
            }
        }
        return new WayReachStats<TCell>(dequeued, hitEdge, hitExit, exitCell);
    }

    // Convenience overload for (int x, int y) callers.
    public static WayReachResult Reach(
        (int x, int y) start,
        Func<int, int, WayReachStep> classify,
        int maxDequeue = DefaultMaxDequeue,
        bool collectDist = false,
        bool stopOnExit = true,
        bool stopOnEdge = false)
    {
        var reached = new HashSet<(int x, int y)>();
        var dist = collectDist ? new Dictionary<(int x, int y), int>() : null;
        var s = Reach(start, TupleOffset, p => classify(p.x, p.y), reached, dist, maxDequeue, stopOnExit, stopOnEdge);
        return new WayReachResult(reached, dist, s.Dequeued, s.HitEdge, s.HitExit, s.ExitCell);
    }
}
