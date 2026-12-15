// Unequip target matching, carried destination slots (excluding the unequipped pouch's own slots),
// already-unequipped check, and block-cause classification for the craft step script.
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIInventory
{
    internal static bool MatchesUnequipGear(AIGoal g, int slot, string gearName, ObjectID item)
    {
        if (g == null || g.kind != GoalKind.Unequip || item == ObjectID.None || string.IsNullOrEmpty(gearName)) return false;
        if (g.slot >= 0 && g.slot != slot) return false;
        if (g.item != ObjectID.None && g.item != item) return false;
        return WantsSlot(g.where, gearName);
    }

    internal static List<int> UnequipTargetSlots(World world, Entity player, int sourceSlot)
    {
        var l = new List<int>();
        for (int i = MainStart(world, player); i < MainEnd(world, player); i++) l.Add(i);
        foreach (var pouch in Pouches(world, player))
        {
            if (pouch.provider == sourceSlot) continue;
            for (int i = pouch.start; i < pouch.end; i++) l.Add(i);
        }
        return l;
    }

    internal static string UnequipAlready(World world, Entity player, ObjectID item, string where, int slot = -1)
    {
        var gears = GearSlots(world, player);
        if (gears.Count == 0) return HandStepDone.UnequipMet(false, "", where, slot, null);
        if (slot >= 0 && !Read(world, player, slot, out _)) return HandStepDone.UnequipMet(false, "", where, slot, null);
        var worn = new List<HandItem>();
        foreach (var gear in gears)
        {
            if (!Read(world, player, gear.slot, out var wornVal)) return HandStepDone.UnequipMet(false, "", where, slot, null);
            if (wornVal.objectID != ObjectID.None)
                worn.Add(new HandItem(gear.slot, wornVal.objectID.ToString(), wornVal.amount, AIGearState.MaxDurability(wornVal), gear.name, WantsSlot(where, gear.name)));
        }
        return HandStepDone.UnequipMet(true, item == ObjectID.None ? "" : item.ToString(), where, slot, worn);
    }

    internal static void UnequipBlockFact(World world, Entity player, AIGoal g, out UnequipBlockKind kind, out string why)
    {
        kind = UnequipBlockKind.None;
        why = "";
        if (g == null || g.kind != GoalKind.Unequip) return;
        var gears = GearSlots(world, player);
        if (gears.Count == 0 || !world.EntityManager.HasBuffer<ContainedObjectsBuffer>(player))
        {
            kind = UnequipBlockKind.Unreadable;
            return;
        }
        var matching = new List<int>();
        foreach (var gear in gears)
        {
            if (!Read(world, player, gear.slot, out var v))
            {
                kind = UnequipBlockKind.Unreadable;
                return;
            }
            if (MatchesUnequipGear(g, gear.slot, gear.name, v.objectID)) matching.Add(gear.slot);
        }
        if (matching.Count == 0) return;

        bool sawEmpty = false;
        string firstStale = "";
        foreach (int gearSlot in matching)
        {
            foreach (int target in UnequipTargetSlots(world, player, gearSlot))
            {
                if (!Read(world, player, target, out var dst) || dst.objectID != ObjectID.None) continue;
                sawEmpty = true;
                var move = SwapMove(world, player, "unequip", gearSlot, target, SlotName(world, player, target), null);
                if (move == null) continue;
                move.count = 1;
                string stale = Stale(world, player, move);
                if (stale == null) return;
                if (string.IsNullOrEmpty(firstStale)) firstStale = stale;
            }
        }
        if (sawEmpty)
        {
            kind = UnequipBlockKind.Rejected;
            why = firstStale;
            return;
        }
        kind = UnequipBlockKind.NoRoom;
    }

    internal static bool CarriedHasRoomFor(World world, Entity player, ContainedObjectsBuffer item)
    {
        if (item.objectID == ObjectID.None) return false;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var inventories = em.GetBuffer<InventoryBuffer>(player, true);
        var info = Info(item);
        foreach (int i in CarriedSlots(world, player))
        {
            if (!Read(world, player, i, out var existing) || SlotAllows(world, player, i, item) != null) continue;
            int invIdx = -1;
            for (int j = 0; j < inventories.Length; j++)
                if (i >= inventories[j].startIndex && i < inventories[j].startIndex + inventories[j].size) { invIdx = j; break; }
            if (invIdx < 0 || inventories[invIdx].objectsGetLockedInPlace || inventories[invIdx].cantAddObjectsToInventory) continue;
            if (existing.objectID == ObjectID.None) return true;
            if (!inventories[invIdx].canOnlyContainOneItemPerSlot && info?.isStackable == true && Identity(existing, item) && existing.amount < 9999)
                return true;
        }
        return false;
    }

    internal static bool CarriedHasRoomForTake(World world, Entity player, ObjectID item, Entity visibleChest)
        => CarriedHasRoomForTake(world, player, item, visibleChest, -1, -1);

    // Checks whether any carried slot can receive the taken item: visible chests inspect real item entries (including auxDataIndex);
    // offscreen chests with unknown variation do not reject empty slots solely on variation-dependent tags or rarity.
    internal static bool CarriedHasRoomForTake(World world, Entity player, ObjectID item, Entity visibleChest, int variation, int chestSlot)
    {
        if (item == ObjectID.None) return false;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        if (visibleChest != Entity.Null && em.Exists(visibleChest) && em.HasBuffer<InventoryBuffer>(visibleChest))
        {
            var chestInv = em.GetBuffer<InventoryBuffer>(visibleChest, true);
            if (chestInv.Length > 0)
            {
                int start = chestInv[0].startIndex, end = start + chestInv[0].size;
                if (chestSlot >= 0)
                {
                    int abs = start + chestSlot;
                    if (abs >= start && abs < end && Read(world, visibleChest, abs, out var exact)
                        && exact.objectID == item && Quantity(exact) > 0 && (variation < 0 || exact.variation == variation))
                        return CarriedHasRoomFor(world, player, exact);
                }
                bool foundAny = false;
                for (int i = start; i < end; i++)
                {
                    if (!Read(world, visibleChest, i, out var x) || x.objectID != item || Quantity(x) <= 0) continue;
                    if (variation >= 0 && x.variation != variation) continue;
                    foundAny = true;
                    if (CarriedHasRoomFor(world, player, x)) return true;
                }
                if (foundAny) return false;
            }
        }
        var inventories = em.GetBuffer<InventoryBuffer>(player, true);
        int probeVar = variation >= 0 ? variation : 0;
        var probe = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = item, amount = 1, variation = probeVar } };
        bool stackable = Info(probe)?.isStackable == true;
        foreach (int i in CarriedSlots(world, player))
        {
            if (!Read(world, player, i, out var existing)) continue;
            int invIdx = -1;
            for (int j = 0; j < inventories.Length; j++)
                if (i >= inventories[j].startIndex && i < inventories[j].startIndex + inventories[j].size) { invIdx = j; break; }
            if (invIdx < 0 || inventories[invIdx].objectsGetLockedInPlace || inventories[invIdx].cantAddObjectsToInventory) continue;
            if (existing.objectID == ObjectID.None)
            {
                if (variation >= 0 ? SlotAllows(world, player, i, probe) == null : SlotAllowsUnknownVariation(world, player, inventories, invIdx, i, item))
                    return true;
                continue;
            }
            if (stackable && !inventories[invIdx].canOnlyContainOneItemPerSlot && existing.objectID == item && existing.amount < 9999
                && (variation < 0 || existing.variation == variation))
                return true;
        }
        return false;
    }

    private static bool SlotAllowsUnknownVariation(World world, Entity player, DynamicBuffer<InventoryBuffer> inventories, int invIdx, int slot, ObjectID item)
    {
        var em = world.EntityManager;
        if (!em.HasBuffer<InventorySlotRequirementBuffer>(player)) return true;
        int local = slot - inventories[invIdx].startIndex;
        var requirements = em.GetBuffer<InventorySlotRequirementBuffer>(player, true);
        foreach (var r in requirements)
        {
            if (r.inventoryIndex != invIdx || (!r.requirementAppliesToAllSlots && r.slotIndex != local)) continue;
            if (r.acceptsObjectIds.Length > 0)
            {
                bool found = false;
                foreach (var id in r.acceptsObjectIds) if (id == item) { found = true; break; }
                if (!found) return false;
            }
            break;
        }
        return true;
    }
}
