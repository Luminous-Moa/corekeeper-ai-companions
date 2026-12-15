using System;
using System.Collections.Generic;
using Unity.Mathematics;

internal static class AIRetreatWaypoint
{
    internal const int LegTiles = 30;

    // Follow the confirmed prefix from the route's origin (or the part of it already walked).
    // Stop at the first closed tile. The endpoint must be far enough for Goto to take a step.
    internal static bool TryPick(int2 origin, int2 me, float2 pos, IReadOnlyList<int2> path,
        Func<int2, bool> passable, Func<int2, bool> knownEnd, out int2 waypoint)
    {
        waypoint = me;
        int end = math.min(path.Count, LegTiles);
        if (end == 0) return false;
        int start = 0;
        // Candidate plans may come from a cached nearby origin. Check that this route really starts from me.
        if (!math.all(me == origin) || math.cmax(math.abs(path[0] - me)) > 1)
        {
            while (start < end && !math.all(path[start] == me)) start++;
            if (start == end) return false;
            start++;
        }

        const float tolerance = AIFarDest.OldTolerance;
        bool found = false;
        int2 previous = me;
        for (int i = start; i < end; i++)
        {
            int2 tile = path[i];
            if (math.cmax(math.abs(tile - previous)) > 1 || !passable(tile)) break;
            previous = tile;
            if (math.all(tile == me) || math.distancesq(pos, (float2)tile) <= tolerance * tolerance || !knownEnd(tile)) continue;
            waypoint = tile;
            found = true;
        }
        return found;
    }
}
