using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

public static partial class AIQuickStack
{
    // The server applied the request posted at postedTick: its applied tick is not before it, the server's tick is past it, and the
    // same request is no longer in the change buffer.
    internal static bool Consumed(World server, Entity player, NetworkTick postedTick, InventoryChangeData change, out NetworkTick curTick, out NetworkTick appliedTick, out bool pending)
    {
        curTick = NetworkTick.Invalid; appliedTick = NetworkTick.Invalid; pending = true;
        var em = server.EntityManager;
        em.CompleteDependencyBeforeRO<UIActionsCD>();
        if (!em.Exists(player) || !em.HasComponent<UIActionsCD>(player)) return false;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            curTick = q.GetSingleton<NetworkTime>().ServerTick;
        }
        appliedTick = em.GetComponentData<UIActionsCD>(player).lastActionTick;
        pending = false;
        bool read = false;
        em.CompleteDependencyBeforeRO<InventoryChangeBuffer>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryChangeBuffer>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                read = true;
                foreach (var entry in em.GetBuffer<InventoryChangeBuffer>(e, true))
                {
                    var a = entry.inventoryChangeData;
                    if (entry.playerEntity == player && a.inventoryAction == change.inventoryAction && a.inventory1 == change.inventory1 && a.index1 == change.index1)
                        pending = true;
                }
            }
        return read && curTick.IsValid && curTick.IsNewerThan(postedTick) && appliedTick.IsValid && !postedTick.IsNewerThan(appliedTick) && !pending;
    }
}
