using System;
using System.Collections.Generic;
using Unity.Entities;

internal struct HotbarTempBorrow
{
    public int Hot, Bag;
    public bool WasPinned;
    public InventoryStamp Displaced;
}

internal static class AIHotbarPinGame
{
    internal static bool HasActiveTempBorrows => AIPlanner.Cur.HotbarTempBorrows.Count != 0;

    internal static bool RefreshStoreMove(World server, Entity player, AIInventoryMove move)
    {
        var g = move.goal;
        if (g == null || !ReferenceEquals(g, AIGoals.Goal)) return true;
        if (g.item == ObjectID.None && g.slot < 0 && move.beforeFrom.objectID != ObjectID.None
            && AIPlanner.IsHotbarPinned(move.beforeFrom.objectID.ToString())) return false;
        string itemName = AIPlanProtocol.LockNameOk(g.itemName) ? g.itemName : g.item.ToString();
        if (!AIPlanner.IsHotbarPinned(itemName)) return true;
        return !AIPlanner.RefreshRunningStoreKeep(server, player) || g.count <= 0
            || move.count <= g.count - AIInventory.MovedForGoal(g);
    }

    private static bool HardPin(int slot, List<PlanStep> steps, int first)
    {
        if (AIBrain.GoalPinsSlot(AIGoals.Goal, slot)) return true;
        if (steps == null) return false;
        for (int i = first; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.Slot == slot || step.Slots != null && Array.IndexOf(step.Slots, slot) >= 0
                || step.SlotPins != null && AISlotPins.Names(step, slot)) return true;
        }
        return false;
    }

    private static HotbarSlotSnapshot Snapshot(int slot, ContainedObjectsBuffer b)
    {
        var s = new HotbarSlotSnapshot { Slot = slot };
        if (b.objectID == ObjectID.None) return s;
        s.ItemId = $"{b.objectID}";
        s.Amount = b.amount;
        s.Broken = PlayerController.ItemIsBroken(b.objectData);
        return s;
    }

    internal static HotbarSlotSnapshot[] ReadMainSnapshots(World server, Entity player,
        DynamicBuffer<ContainedObjectsBuffer> buf, out int heldSlot)
        => ReadSlots(server, player, buf, false, out heldSlot, out _, out _);

    private static HotbarSlotSnapshot[] ReadSlots(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        bool hotOnly, out int heldSlot, out int chosenMask, out int hardMask)
    {
        var em = server.EntityManager;
        heldSlot = AIInventory.HeldSlot(server, player);
        var plan = AIPlanner.Cur.Plan;
        var steps = plan.Current == null ? null : plan.Steps();
        chosenMask = hardMask = 0;
        AIInventory.ChosenSlots(out int mining, out int weapon);
        int end = hotOnly ? Math.Min(10, buf.Length) : AIBody.MainEnd(em, player, buf.Length);
        var slots = new HotbarSlotSnapshot[end];
        for (int i = 0; i < end; i++)
        {
            var b = buf[i];
            slots[i] = Snapshot(i, b);
            bool chosen = i == mining || i == weapon;
            bool hard = HardPin(i, steps, plan.Index);
            if (i < 10 && chosen) chosenMask |= 1 << i;
            if (i < 10 && hard) hardMask |= 1 << i;
            slots[i].SlotPinned = chosen || hard;
            if (slots[i].Empty) continue;
            string type = AIInventory.Info(b)?.objectType.ToString() ?? "";
            slots[i].IsGear = AIHandCapabilities.IsGearKind(type);
            slots[i].IsWeapon = AIHandCapabilities.IsWeapon(type);
            slots[i].IsHandTool = AIHandCapabilities.IsHandTool(type, slots[i].ItemId) || AICombatDecide.DamagingTool(type);
        }
        return slots;
    }

    internal static int ProtectedMask(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf)
    {
        var pins = AIPlanner.HotbarPinReadOnly();
        if (pins.Count == 0) return 0;
        var slots = new HotbarSlotSnapshot[Math.Min(10, buf.Length)];
        for (int i = 0; i < slots.Length; i++) slots[i] = Snapshot(i, buf[i]);
        return AIHotbarPin.ProtectedHotbarMask(slots, pins.IsPinned);
    }

    internal static int ProtectedMask(World server, Entity player)
    {
        if (AIPlanner.HotbarPinCount == 0 || !server.EntityManager.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        return ProtectedMask(server, player, server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player, true));
    }

    internal static bool IsSlotProtected(World server, Entity player, int slot)
        => slot >= 0 && slot < 10 && (ProtectedMask(server, player) & (1 << slot)) != 0;

    internal static int WorkSlot(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        int replaceBrokenFrom = -1)
    {
        int n = Math.Min(10, buf.Length);
        for (int i = 0; i < n; i++)
            if (buf[i].objectID == ObjectID.None) return i;

        int mask = ProtectedMask(server, player, buf);
        AIInventory.ChosenSlots(out int mining, out int weapon);
        int fallback = -1;
        for (int i = n - 1; i >= 0; i--)
        {
            if (i == mining || i == weapon) continue;
            bool pinned = (mask & (1 << i)) != 0;
            if (replaceBrokenFrom >= 0 && buf[i].objectID == buf[replaceBrokenFrom].objectID
                && PlayerController.ItemIsBroken(buf[i].objectData)
                && (!pinned || !PlayerController.ItemIsBroken(buf[replaceBrokenFrom].objectData))) return i;
            if (pinned || fallback >= 0) continue;
            var info = AIInventory.Info(buf[i]);
            if (info == null || info.objectType != ObjectType.MiningPick && info.objectType != ObjectType.MeleeWeapon)
            {
                if (replaceBrokenFrom < 0) return i;
                fallback = i;
            }
        }
        return fallback;
    }

    private static bool Swap(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int hot, int bag)
    {
        if (!AIInventory.Can(server, player, hot, SlotAct.FromBag) || !AIInventory.Can(server, player, bag, SlotAct.FromBag)) return false;
        var a = buf[hot]; var b = buf[bag];
        AIQuickStack.SwapSlots(server.EntityManager, player, buf, hot, bag);
        AIMaintenance.NoteSwap(hot, a, bag, b);
        return true;
    }

    internal static void TryEnsurePins(World server, Entity player, string why)
    {
        if (!string.IsNullOrEmpty(AIInventory.Gate(server, player))) return;
        var pins = AIPlanner.HotbarPinSync();
        if (pins.Count == 0) return;
        var buf = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player);
        var slots = ReadMainSnapshots(server, player, buf, out int held);
        foreach (var pair in AIHotbarPin.PlanEnsureSwaps(slots, pins.Items, held))
        {
            if (!Swap(server, player, buf, pair.hot, pair.bag)) break;
            AIPlayerSpikeMod.Log($"HOTBAR-PIN: ensure ({why}) {buf[pair.hot].objectID} bag{pair.bag} -> hot{pair.hot}");
        }
    }

    internal static int BorrowSlot(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        int keep, int keep2, int held, bool allowArmAndGear)
        => BorrowSlot(server, player, buf, keep, keep2, held, allowArmAndGear, out _);

    private static int BorrowSlot(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        int keep, int keep2, int held, bool allowArmAndGear, out bool wasPinned)
    {
        wasPinned = false;
        var pins = AIPlanner.HotbarPinSync();
        if (pins.Count == 0) return -1;
        var slots = ReadSlots(server, player, buf, true, out _, out int chosen, out int hard);
        int mask = AIHotbarPin.ProtectedHotbarMask(slots, pins.IsPinned);
        int borrowedPin = -1;
        foreach (var loan in AIPlanner.Cur.HotbarTempBorrows)
            if (loan.WasPinned) { borrowedPin = loan.Hot; break; }
        int hot = AIHotbarPin.PickBorrowSlot(slots, mask, keep, keep2, held, allowArmAndGear, chosen, hard, borrowedPin);
        wasPinned = hot >= 0 && (mask & (1 << hot)) != 0;
        return hot;
    }

    internal static bool CanBorrowHotbarSlot(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        int keep, int keep2, int held, bool allowArmAndGear)
        => BorrowSlot(server, player, buf, keep, keep2, held, allowArmAndGear) >= 0;

    internal static bool TryBorrowHotbarSlot(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf,
        int bagSlot, int keep, int keep2, int held, bool allowArmAndGear, string reason, out int hotSlot)
    {
        hotSlot = BorrowSlot(server, player, buf, keep, keep2, held, allowArmAndGear, out bool wasPinned);
        if (hotSlot < 0 || bagSlot < 10 || bagSlot >= buf.Length) return false;
        var record = new HotbarTempBorrow { Hot = hotSlot, Bag = bagSlot, WasPinned = wasPinned, Displaced = AIInventory.Stamp(buf[hotSlot]) };
        if (!Swap(server, player, buf, hotSlot, bagSlot)) return false;
        // Reusing a hot slot must retain the original displaced item underneath the new swap.
        AIPlanner.Cur.HotbarTempBorrows.Add(record);
        AIPlayerSpikeMod.Log($"HOTBAR-PIN: temp borrow ({reason}) bag{bagSlot} <-> hot{hotSlot}");
        return true;
    }

    internal static void RestoreAllBorrows(World server, Entity player, string why)
    {
        var stack = AIPlanner.Cur.HotbarTempBorrows;
        if (stack.Count == 0) return;
        bool live = server != null && server.IsCreated && server.EntityManager.Exists(player)
            && server.EntityManager.HasBuffer<ContainedObjectsBuffer>(player);
        var buf = live ? server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player) : default;
        while (stack.Count > 0)
        {
            var r = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            bool restored = live && r.Bag < buf.Length && r.Hot < buf.Length
                && AIHotbarPin.CanRestoreBorrow(r.Displaced, AIInventory.Stamp(buf[r.Bag]), AIInventory.Stamp(buf[r.Hot]),
                    (ProtectedMask(server, player, buf) & (1 << r.Hot)) != 0)
                && Swap(server, player, buf, r.Hot, r.Bag);
            AIPlayerSpikeMod.Log($"HOTBAR-PIN: temp borrow {(restored ? "restored" : "restore skipped")} ({why}) bag{r.Bag} <-> hot{r.Hot}");
        }
    }
}
