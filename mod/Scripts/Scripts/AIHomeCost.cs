// AIHomeCost — walk-only tile cost matching PlanBatch.ReadFact for the home distance map.
//   Map  — out-of-view cost using only AITravel memory and door rules (no tr.Read).
//   Live — in-view cost from live tile layers, objects, and doors; falls back to Map out of view.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal static class AIHomeCost
{
    internal static int Map(int2 t)
    {
        if (!AITravel.TryGetObservedTile(t, out var obs)) return -1;
        if (obs.WaterOverGround) return -1;
        if (obs.State != AITravel.MapWalk
            && (obs.Why == AIMapWhy.Wall || obs.Why == AIMapWhy.ImmuneWall || obs.Why == AIMapWhy.Root
                || obs.Why == AIMapWhy.Water || obs.Why == AIMapWhy.Pit || obs.Why == AIMapWhy.Lava))
            return -1;
        bool pass = AIEdge.PassDoorTile(t);
        if (!AIWayRules.OutOfViewWalkAllowed(obs.State, pass, pass && AIEdge.IsWalkDoorTile(t))) return -1;
        return AIWayRules.WalkSurfaceCost(false, pass, false, false);
    }

    internal static int Live(World server, AITileReader tr, int2 t, float3 pos, HashSet<int2> blocked)
    {
        if (!AIVision.CanSee(pos, t)) return Map(t);
        tr.Read(t, out var cell);
        if (cell.HasWall || !cell.Walkable || cell.HasWater && !cell.HasBridge) return -1;
        bool b = blocked != null && blocked.Contains(t);
        bool pass = AIEdge.PassDoorTile(t);
        return AIWayRules.WalkSurfaceCost(true, pass, b, pass && b && AIEdge.DoorAt(server, t, pos) != null);
    }
}
