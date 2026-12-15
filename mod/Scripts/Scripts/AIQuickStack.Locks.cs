// AIQuickStack — where a round's locks are (the run: AIQuickStack.cs; the states: Core/AIQuickStackRules.cs). Read by the tick,
// which takes them off again, and by the save, which writes them unlocked.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIQuickStack
{
    // what a member's round is known by here: its character and its state (the rest of the run: Run in AIQuickStack.cs)
    private class Holder
    {
        public readonly QsState St = new QsState();
        public Entity Player;
    }
    private static readonly Dictionary<string, Holder> _runs = new Dictionary<string, Holder>(StringComparer.Ordinal);

    // A character saved while a round of its holds the wait, or still owns locks after giving it back, is saved with that slot
    // unlocked when the slot is one the round's locks may be on: a carried slot, or one the round posted a toggle for (a pouch
    // taken off in the middle of a round is carried no more — its locked slots are still the round's).
    internal static bool ShouldMaskCarriedLocks(World server, Entity player, int slot)
    {
        foreach (var r in _runs.Values)
            if (r.Player == player && AIQuickStackRules.MasksSave(r.St.Busy, r.St.Owns))
                return AIQuickStackRules.InLockScope(slot, AIInventory.CarriedSlots(server, player), r.St.PostedSlots);
        return false;
    }

    // the carried slots whose lock reads true (an empty slot too), ascending
    internal static List<int> LockedCarried(World server, Entity player) => LockedIn(server, player, null);
    // the slots of a round's lock scope (the carried ones and those it posted a toggle for) whose lock reads true, ascending
    private static List<int> LockedIn(World server, Entity player, ICollection<int> posted)
    {
        var l = new List<int>(); var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<LockedObjectsBuffer>(player)) return l;
        var carried = AIInventory.CarriedSlots(server, player);
        var locks = em.GetBuffer<LockedObjectsBuffer>(player, true);
        for (int i = 0; i < locks.Length; i++) if (locks[i].Value && AIQuickStackRules.InLockScope(i, carried, posted)) l.Add(i);
        return l;
    }
}
