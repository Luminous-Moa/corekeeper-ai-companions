// Unequip target matching, carried destination slots (excluding the unequipped pouch's own slots),
// already-unequipped check, and block-cause classification for the craft step script.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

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
        var gears = SlotsFor(world, player, SlotAct.Wear);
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
        var gears = SlotsFor(world, player, SlotAct.Wear);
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

    // the slot of entity that item goes into: the first it stacks on, else the first empty one (-1: none). room: how many that slot takes
    internal static int Destination(World world, Entity entity, ContainedObjectsBuffer item, bool mainOnly, out int room)
    {
        room = 0; var em = world.EntityManager;
        if (!em.Exists(entity) || !em.HasBuffer<InventoryBuffer>(entity) || !em.HasBuffer<ContainedObjectsBuffer>(entity)) return -1;
        var inventories = em.GetBuffer<InventoryBuffer>(entity, true); int start = mainOnly ? MainStart(world, entity) : inventories.Length > 0 ? inventories[0].startIndex : 0;
        int end = mainOnly ? MainEnd(world, entity) : inventories.Length > 0 ? inventories[0].startIndex + inventories[0].size : 0;
        int empty = -1;
        for (int i = start; i < end; i++)
        {
            if (!Read(world, entity, i, out var existing)) continue;
            int n = SlotRoom(world, entity, i, item, existing);
            if (n <= 0 || existing.objectID == ObjectID.None && empty >= 0) continue;
            room = n;
            if (existing.objectID != ObjectID.None) return i;
            empty = i;
        }
        return empty;
    }
    internal static bool HasStoreRoom(World world, Entity chest, ContainedObjectsBuffer item) =>
        item.objectID != ObjectID.None && Destination(world, chest, item, false, out int room) >= 0 && room > 0;

    internal static int MenuMaximum(World world, Entity player, AIInventoryMove move)
    {
        int maximum = Quantity(move.beforeFrom);
        if (move.mode == "use") return maximum;
        if (move.UsesSingleSlotQuantity) return 1;
        if (move.IsBagAmountMove)
        {
            maximum = math.min(maximum, SlotRoom(world, move.toEntity, move.to, move.beforeFrom, move.beforeTo));
        }
        var goal = MenuGoal(world, player, move);
        if (move.mode == "store" && goal != null && goal.keep >= 0) maximum = math.min(maximum, math.max(0, Available(world, player, move.beforeFrom.objectID) - goal.keep));
        return maximum;
    }

    internal static int ShareTakeCap(int2 tile, ObjectID item, int inChest, int count, bool record = false, bool ignoreNoWay = false)
    {
        if (count > 0 && item != ObjectID.None)
            try { return math.max(0, AIShare.ChestTakeAllowed(item.ToString(), tile.x, tile.y, inChest, count, out _, record, ignoreNoWay)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: share take cap failed (as before)", e); }
        return count;
    }

    internal static bool TakeRouteLimited(ObjectID item, int? reachable = null) =>
        AIShare.UsableNear(item.ToString()).MineChestNow > (reachable ?? AIShare.Usable(item.ToString()).MineChestNow);

    internal static bool CurrentTake(World world, Entity player, AIInventoryMove move, AIGoal original)
        => original != null && ReferenceEquals(move.goal, original) && ReferenceEquals(MenuGoal(world, player, move), original)
           && (original.count <= 0 || move.count <= MenuRequestedCount(original));

    private static int GoalSourceSlot(World world, AIInventoryMove move)
        => move.mode != "take" || move.from < 0 ? move.from : ChestLocalSlot(world, move.fromEntity, move.from);

    // a chest's buffer slot counted from the chest's first one, as a goal and the gear ledger name it (-1: not known)
    internal static int ChestLocalSlot(World world, Entity chest, int slot)
    {
        var em = world.EntityManager;
        if (slot < 0 || !em.Exists(chest) || !em.HasBuffer<InventoryBuffer>(chest)) return -1;
        var inv = em.GetBuffer<InventoryBuffer>(chest, true);
        return inv.Length > 0 ? slot - inv[0].startIndex : -1;
    }

    internal static bool TryTakeSlot(World world, Entity chest, int slot, ObjectID item, out int count)
    {
        count = 0;
        var em = world.EntityManager;
        if (!em.Exists(chest) || !em.HasBuffer<InventoryBuffer>(chest)) return false;
        var inv = em.GetBuffer<InventoryBuffer>(chest, true);
        if (inv.Length == 0) return false;
        if (slot < 0 || slot >= inv[0].size) return true;
        if (!Read(world, chest, inv[0].startIndex + slot, out var source)) return false;
        if (source.objectID == item) count = Quantity(source);
        return true;
    }

    internal static bool TryErrandCount(World world, Entity chest, AIInventoryMove move, out int count)
        => move.errandExactSlot ? TryTakeSlot(world, chest, move.errandSlot, move.errandItem, out count)
            : TryChestCount(world, chest, move.errandItem, move.errandVariation, out count);

    internal static int ChestCount(World world, Entity chest, ObjectID id, int variation)
        => TryChestCount(world, chest, id, variation, out int count) ? count : 0;

    internal static bool TryChestCount(World world, Entity chest, ObjectID id, int variation, out int count)
    {
        count = 0;
        var em = world.EntityManager; if (!em.Exists(chest) || !em.HasBuffer<InventoryBuffer>(chest)) return false;
        var inv = em.GetBuffer<InventoryBuffer>(chest, true); if (inv.Length == 0) return false;
        for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++)
        {
            if (!Read(world, chest, i, out var x)) return false;
            if (x.objectID == id && (variation < 0 || x.variation == variation)) count += Quantity(x);
        }
        return true;
    }

    internal static int ChestRoom(World world, Entity chest, ContainedObjectsBuffer item)
        => TryChestRoom(world, chest, item, out int room) ? room : 0;

    internal static bool TryChestRoom(World world, Entity chest, ContainedObjectsBuffer item, out int room)
    {
        room = 0;
        var em = world.EntityManager;
        if (item.objectID == ObjectID.None || !em.Exists(chest) || !em.HasBuffer<InventoryBuffer>(chest)) return false;
        var inv = em.GetBuffer<InventoryBuffer>(chest, true); if (inv.Length == 0) return false;
        long total = 0;
        for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++)
        {
            if (!Read(world, chest, i, out var x)) return false;
            total += SlotRoom(world, chest, i, item, x);
        }
        room = (int)math.min(total, int.MaxValue);
        return true;
    }

    internal const string BagRoomWords = "가방·파우치에 꺼낸 물품을 받을 자리가 없음";
    private static FailureReasonFact? ErrandStaleFact(World world, Entity player, AIInventoryMove m, out ErrandFailKind kind)
    {
        kind = ErrandFailKind.Other;
        var mem = ErrandMemory(m);
        if (mem == null) return FailureReasonFact.Fixed("고른 상자의 기억이 사라짐(부서졌거나 다른 것으로 바뀜)");
        string gate = Gate(world, player); if (gate != null) return FailureReasonFact.Fixed(gate);
        if (m.mode == "errand_store")
        {
            if (!Read(world, player, m.from, out var now)) return FailureReasonFact.Fixed("넣을 물품의 칸을 읽지 못함");
            if (now.objectID != m.beforeFrom.objectID || Quantity(now) < m.count)
            { kind = ErrandFailKind.NoItem; return FailureReasonFact.Fixed("넣을 수량보다 가방 물품이 적음"); }
            if (!now.EqualsExact(m.beforeFrom) || !IsCarried(world, player, m.from))
                return FailureReasonFact.Fixed("넣을 물품의 칸/상태가 바뀜");
        }
        if (m.mode == "errand_equip" && !SlotsFor(world, player, SlotAct.Wear).Exists(x => x.name == m.destination)) return FailureReasonFact.Fixed("고른 착용 칸이 지금 활성 장비에 없음");
        // 가방상자 검수 2 s7: the hotbar room is known before the walk (the bag now), so it is not found only at the chest
        if (m.mode == "errand_hold" && ChestHoldSlot(world, player, m.errandItem) < 0) return FailureReasonFact.Fixed("핫바에 빈 칸이 없고 남은 칸이 손에 든 물품·장비·도구뿐이라 맞바꾸지 않음(핫바 칸 하나를 비우면 됨)");
        if (m.mode == "errand_take")
        {
            var visible = MenuVisibleChest(world, player, mem);
            if (m.errandExactSlot && visible != Entity.Null)
            {
                if (!TryErrandCount(world, visible, m, out int has)) return FailureReasonFact.Fixed("지정한 상자 칸을 읽지 못함");
                if (has <= 0) { kind = ErrandFailKind.MissingItem; return FailureReasonFact.Fixed("지정한 상자 칸에 꺼낼 물품이 없음"); }
            }
            if (!CarriedHasRoomForTake(world, player, m.errandItem, visible, m.errandVariation, m.errandSlot))
            { kind = ErrandFailKind.BagNoRoom; return FailureReasonFact.Fixed(BagRoomWords); }
        }
        return null;
    }

    internal const int MaxStackAmount = 9999;

    private static bool TryFindWritableInventory(DynamicBuffer<InventoryBuffer> inventories, int slot, out int invIdx)
    {
        for (int j = 0; j < inventories.Length; j++)
        {
            var inv = inventories[j];
            if (slot < inv.startIndex || slot >= inv.startIndex + inv.size) continue;
            invIdx = j;
            return !inv.objectsGetLockedInPlace && !inv.cantAddObjectsToInventory;
        }
        invIdx = -1;
        return false;
    }

    private static int SlotRoom(World world, Entity target, int slot, ContainedObjectsBuffer item, ContainedObjectsBuffer existing)
    {
        var em = world.EntityManager;
        if (item.objectID == ObjectID.None || !em.HasBuffer<InventoryBuffer>(target) || SlotAllows(world, target, slot, item) != null) return 0;
        var inventories = em.GetBuffer<InventoryBuffer>(target, true);
        if (!TryFindWritableInventory(inventories, slot, out int invIdx)) return 0;
        bool stack = !inventories[invIdx].canOnlyContainOneItemPerSlot && Info(item)?.isStackable == true;
        if (existing.objectID == ObjectID.None) return stack ? MaxStackAmount : 1;
        return stack && Identity(existing, item) ? System.Math.Max(0, MaxStackAmount - existing.amount) : 0;
    }

    // what must be the same for two slots to stack (Identity's values)
    internal static StackKey KeyOf(ContainedObjectsBuffer x) => new StackKey((int)x.objectID, x.variation, x.auxDataIndex);

    private static int CarriedDestination(World world, Entity player, ContainedObjectsBuffer item, out int room)
    {
        room = 0;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        foreach (int i in CarriedSlots(world, player))
            if (Read(world, player, i, out var existing) && (room = SlotRoom(world, player, i, item, existing)) > 0) return i;
        return -1;
    }

    internal static bool CarriedHasRoomFor(World world, Entity player, ContainedObjectsBuffer item)
        => CarriedDestination(world, player, item, out _) >= 0;

    // Simulates placing taken materials into carried slots (main bag + pouches) and checks whether the full craft output fits in the main bag.
    internal static bool CraftBagFitsTakes(World world, Entity player, ObjectID outputId, IReadOnlyList<(ObjectID id, int count)> takes, int outputCount = 1)
    {
        if (outputId == ObjectID.None) return true;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var carried = CarriedSlots(world, player);
        if (carried.Count == 0) return false;
        int mainStart = MainStart(world, player), mainEnd = MainEnd(world, player);
        var sim = new ContainedObjectsBuffer[carried.Count];
        var isMain = new bool[carried.Count];
        for (int i = 0; i < carried.Count; i++)
        {
            int slot = carried[i];
            isMain[i] = slot >= mainStart && slot < mainEnd;
            Read(world, player, slot, out sim[i]);
        }
        if (takes != null)
        {
            for (int t = 0; t < takes.Count; t++)
            {
                var (matId, cnt) = takes[t];
                if (matId == ObjectID.None || cnt <= 0) continue;
                int rem = cnt;
                var sample = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = matId, amount = 1 } };
                for (int i = 0; i < sim.Length && rem > 0; i++)
                {
                    if (sim[i].objectID == ObjectID.None) continue;
                    int room = SlotRoom(world, player, carried[i], sample, sim[i]);
                    if (room <= 0) continue;
                    int add = math.min(rem, room);
                    sim[i].objectData.amount += add;
                    rem -= add;
                }
                for (int i = 0; i < sim.Length && rem > 0; i++)
                {
                    if (sim[i].objectID != ObjectID.None) continue;
                    int room = SlotRoom(world, player, carried[i], sample, sim[i]);
                    if (room <= 0) continue;
                    int add = math.min(rem, room);
                    sim[i] = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = matId, amount = add } };
                    rem -= add;
                }
                if (rem > 0) return false;
            }
        }
        int outRem = math.max(1, outputCount);
        var output = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = outputId, amount = 1 } };
        for (int i = 0; i < sim.Length && outRem > 0; i++)
        {
            if (!isMain[i] || sim[i].objectID == ObjectID.None) continue;
            int room = SlotRoom(world, player, carried[i], output, sim[i]);
            if (room <= 0) continue;
            int add = math.min(outRem, room);
            sim[i].objectData.amount += add;
            outRem -= add;
        }
        for (int i = 0; i < sim.Length && outRem > 0; i++)
        {
            if (!isMain[i] || sim[i].objectID != ObjectID.None) continue;
            int room = SlotRoom(world, player, carried[i], output, sim[i]);
            if (room <= 0) continue;
            int add = math.min(outRem, room);
            sim[i] = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = outputId, amount = add } };
            outRem -= add;
        }
        return outRem <= 0;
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
            if (Read(world, player, i, out var existing)
                && CarriedSlotCanTakeOffscreen(world, player, inventories, i, existing, probe, item, variation, stackable))
                return true;
        return false;
    }

    private static bool CarriedSlotCanTakeOffscreen(World world, Entity player, DynamicBuffer<InventoryBuffer> inventories, int slot, ContainedObjectsBuffer existing, ContainedObjectsBuffer probe, ObjectID item, int variation, bool stackable)
    {
        if (!TryFindWritableInventory(inventories, slot, out int invIdx)) return false;
        if (existing.objectID == ObjectID.None)
            return variation >= 0 ? SlotAllows(world, player, slot, probe) == null : SlotAllowsUnknownVariation(world, player, inventories, invIdx, slot, item);
        return stackable && !inventories[invIdx].canOnlyContainOneItemPerSlot && existing.objectID == item
            && existing.amount < MaxStackAmount && (variation < 0 || existing.variation == variation)
            && SlotAllows(world, player, slot, existing) == null;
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

    // The slots an equip puts into: the worn gear (preset -1), or the parts of that preset.
    internal static List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> EquipSlots(World world, Entity player, int preset)
        => preset == -1 ? SlotsFor(world, player, SlotAct.Wear) : PresetSlots(world, player, preset);
    // The gear set whose slot holds the item (null: none).
    private static string InSetWhy(World world, Entity player, ObjectID item)
    {
        foreach (var s in SlotsFor(world, player, SlotAct.WearSet))
            if (AIGearSets.HasSet(s.preset) && Read(world, player, s.slot, out var a) && a.objectID == item) return $"가방에 없음. '{AIGearSets.NameOf(s.preset)}' 세팅의 {GearParts.Name(s.name)} 칸에 있음";
        return null;
    }
    private static string CheckEquipType(World world, Entity player, ObjectID item, int slot, int preset)
    {
        for (int i = MainStart(world, player); i < MainEnd(world, player); i++)
        {
            if ((slot < 0 || slot == i) && Read(world, player, i, out var a) && a.objectID == item)
            {
                var info = Info(a);
                if (info == null || EquipSlots(world, player, preset).Exists(x => x.type == info.objectType)) return null;
                return preset != -1 && SlotsFor(world, player, SlotAct.Wear).Exists(x => x.type == info.objectType)
                    ? $"'{item}'은(는) 세팅에 넣는 부위의 장비가 아님(set 없이 equip)" : AIInventoryGoalForm.EquipTypeMismatch(item.ToString());
            }
        }
        return null;
    }

    internal static int UseHotbarMoveRank(World world, Entity player, AIInventoryMove move)
    {
        bool destEmpty = move.beforeTo.objectID == ObjectID.None;
        bool destProtected = false;
        if (!destEmpty)
        {
            var toInfo = Info(move.beforeTo);
            if (toInfo != null)
            {
                string toType = toInfo.objectType.ToString();
                destProtected = AIHandCapabilities.IsGearKind(toType) || HoldKind(move.beforeTo.objectID, toType);
            }
        }
        return AIInventoryRules.UseHotbarRank(move.from == move.to, destEmpty, destProtected, AIHotbarPinGame.IsSlotProtected(world, player, move.to));
    }

    // Collects worn gear slots and empty functional gear slots (excluding vanity_*) in a single pass.
    public static void GearSlotFacts(World world, Entity player, out List<StockWornSlotFact> worn, out List<string> empty)
    {
        worn = new List<StockWornSlotFact>();
        empty = new List<string>();
        foreach (var s in SlotsFor(world, player, SlotAct.Wear))
        {
            if (!Read(world, player, s.slot, out var item)) continue;
            if (item.objectID != ObjectID.None) worn.Add(AIGearState.WornSlot(s.name, s.slot, item, Quantity(item)));
            else if (!s.name.StartsWith("vanity_", StringComparison.Ordinal)) empty.Add(s.name);
        }
    }

    // the worn slots as values (the words: AIReportStock.WornText)
    public static List<StockWornSlotFact> WornFacts(World world, Entity player)
    {
        GearSlotFacts(world, player, out var worn, out _);
        return worn;
    }
}
