using Unity.Entities;

public static partial class AIQuickStack
{
    // Two slots of a player's inventory exchanged in the buffer itself (a hand tool brought into the hotbar). The slots' locks go
    // with their contents, as the game's own slot swap does (InventoryUtility.Swap): a lock never stays on the slot its item left,
    // and a slot that is empty after the exchange is unlocked.
    internal static void SwapSlots(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int a, int b)
    {
        var item = buf[a]; buf[a] = buf[b]; buf[b] = item;
        if (!em.HasBuffer<LockedObjectsBuffer>(player)) return;
        var locks = em.GetBuffer<LockedObjectsBuffer>(player);
        if (a < 0 || b < 0 || a >= locks.Length || b >= locks.Length) return;
        var la = locks[a]; var lb = locks[b];
        bool toA = lb.Value && buf[a].objectID != ObjectID.None, toB = la.Value && buf[b].objectID != ObjectID.None;
        la.Value = toA; lb.Value = toB;
        locks[a] = la; locks[b] = lb;
    }
}
