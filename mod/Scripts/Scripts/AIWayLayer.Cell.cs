using System;
using System.Collections.Generic;
using Unity.Mathematics;

internal static partial class AIWayLayer
{
    // In-view 4-way flood adapters over Core AIWayRules.Reach and AIDoorPass.ReachThroughDoors.
    internal static class Cell
    {
        private static readonly Func<int2, int, int, int2> Int2Offset = (p, dx, dy) => new int2(p.x + dx, p.y + dy);

        internal static HashSet<int2> ReachInView(
            AITileReader tr,
            float3 viewPos,
            int2 me,
            HashSet<int2> objBlocked,
            Dictionary<int2, int> reachDist = null)
        {
            var seen = new HashSet<int2>();
            AIWayRules.Reach(
                me,
                Int2Offset,
                n => AIVision.CanSee(viewPos, n) && tr.Walkable(n) && !objBlocked.Contains(n) ? WayReachStep.Pass : WayReachStep.Block,
                seen,
                reachDist,
                AIWayRules.DefaultMaxDequeue);
            return seen;
        }

        internal static HashSet<(int x, int y)> ReachInViewDoors(
            AITileReader tr,
            float3 viewPos,
            int2 me,
            HashSet<int2> objBlocked)
            => AIDoorPass.ReachThroughDoors(
                (me.x, me.y),
                t => { var n = new int2(t.x, t.y); return AIVision.CanSee(viewPos, n) && tr.Walkable(n) && !objBlocked.Contains(n); },
                t => { var n = new int2(t.x, t.y); return AIVision.CanSee(viewPos, n) && tr.Walkable(n) && objBlocked.Contains(n) && AIEdge.PassDoorTile(n); });
    }
}
