// AIInventory.WatchSlots — the member's bag compared with the last look, told to every pin that follows a piece (SlotPin.Follow).
// A look that sees nothing changed, or one slot only (a tool used), allocates nothing.
using System.Text;
using Unity.Entities;

public static partial class AIInventory
{
    internal static void WatchSlots(World world, Entity player)
    {
        if (world == null || !world.IsCreated) return;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var look = S.look;
        bool first = look.Now == null || look.Now.Length != buf.Length;
        if (first) { look.Was = new InventoryStamp[buf.Length]; look.Now = new InventoryStamp[buf.Length]; }
        int changed = 0;
        for (int i = 0; i < buf.Length; i++) if (!Seen(buf[i]).Exact(look.Now[i])) changed++;
        if (changed == 0) return;
        var was = look.Was; look.Was = look.Now; look.Now = was;
        for (int i = 0; i < buf.Length; i++) look.Now[i] = Seen(buf[i]);
        look.To.Clear(); look.Turn++;
        if (!first && changed > 1) FindMoves(world, player, look);
        AIMaintenance.FollowPins(look);
        AIPlanner.FollowPins(look);
    }
    // the piece of that pin was taken back from the salvage station into that slot: every pin of it has it there again
    internal static void PinReturned(SlotPin pin, int slot)
    {
        if (pin == null) return;
        var look = S.look; look.Returned = pin; look.ReturnedTo = slot;
        try { AIMaintenance.FollowPins(look); AIPlanner.FollowPins(look); }
        finally { look.Returned = null; }
        pin.Back(slot);
    }
    // the values Exact compares, without the game's item table
    private static InventoryStamp Seen(ContainedObjectsBuffer x) => new InventoryStamp((int)x.objectID, x.variation, x.auxDataIndex, x.amount, x.variationUpdateCount, false);
    // apart from WatchSlots: the lambda's captured values are allocated where the method they belong to begins
    private static void FindMoves(World world, Entity player, SlotLook look)
    {
        look.FindMoves(slot => Can(world, player, slot, SlotAct.Own));
        if (look.To.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var kv in look.To) sb.Append(' ').Append(kv.Key).Append("->").Append(kv.Value);
        AIPlayerSpikeMod.Log($"BAG {AIAgent.Cur.Name}: slots moved{sb}");
    }
}
