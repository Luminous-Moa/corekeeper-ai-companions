using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

public static partial class AIQuickStack
{
    // The entities the game's press would send to from pos, in its order: the server's collision world asked the way
    // InventoryUtility.GetNearbyChestsEntityWithDistanceSorted asks it (sphere 10, BelongsTo all, CollidesWith 1; every hit of an
    // entity with InventoryAutoTransferEnabledCD and LocalTransform), put in the game's own order (AIQuickStackRules.FirstHits:
    // hit distances within 0.05 of each other go by the entity's x, then z) and cut at the first 20. The player itself is left out
    // of what is returned, after the cut.
    // false with why: the collision world was not read, or the game's order of these hits is not one any sort gives alike — the
    // caller gives this round up.
    internal static bool Receivers(World server, Entity player, float3 pos, List<Entity> into, out string why)
    {
        into.Clear(); why = "";
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>()))
        {
            if (q.CalculateEntityCount() != 1) { why = "충돌 세계를 읽지 못함"; return false; }
            em.CompleteAllTrackedJobs();
            var world = q.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
            var hits = new NativeList<DistanceHit>(Allocator.Temp);
            try
            {
                var filter = new CollisionFilter { BelongsTo = uint.MaxValue, CollidesWith = 1u };
                if (!world.OverlapSphere(pos, AIQuickStackRules.Radius, ref hits, filter)) return true;
                var found = new List<Entity>(); var rows = new List<QsHit>();
                for (int i = 0; i < hits.Length; i++)
                {
                    var e = hits[i].Entity;
                    if (!em.Exists(e) || !em.HasComponent<InventoryAutoTransferEnabledCD>(e) || !em.HasComponent<LocalTransform>(e)) continue;
                    var at = em.GetComponentData<LocalTransform>(e).Position;
                    found.Add(e); rows.Add(new QsHit { Key = e.Index, Distance = hits[i].Distance, X = at.x, Z = at.z });
                }
                var first = new List<int>();
                if (!AIQuickStackRules.FirstHits(rows, AIQuickStackRules.MaxChests, first)) { why = "수신 상자의 게임 순서를 정할 수 없음(거리 차 0.05 안에서 순서가 엇갈림)"; return false; }
                foreach (int i in first) if (found[i] != player) into.Add(found[i]);
                return true;
            }
            finally { hits.Dispose(); }
        }
    }
}
