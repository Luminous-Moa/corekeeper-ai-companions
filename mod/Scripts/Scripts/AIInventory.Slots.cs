// AIInventory.Slots — the one place that reads which of the player's slots is what: the main bag, the pouches, the gear slots,
// the presets, the upgrade slot. Which act takes which kind is the table in Core/AISlotActs.cs.
// The game keeps every gear slot (each preset's, pet, vanity) and the upgrade slot in the player's ContainedObjectsBuffer only,
// inside no InventoryBuffer; the main bag and the pouches are InventoryBuffers.
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIInventory
{
    // The slots this act takes, in the order: main bag, pouches, gear, the presets not worn, the upgrade slot. name and type are the
    // gear slot's own (empty for a bag or pouch slot), preset the one a Worn or SetSlot slot belongs to (-1: none).
    internal static List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> SlotsFor(World world, Entity player, SlotAct act)
    {
        if (act == SlotAct.ArmorAlert) return GearSlots(world, player, armorOnly: true);
        var l = new List<(string name, int slot, ObjectType type, SlotKind kind, int preset)>();
        foreach (var c in BagSlots(world, player, act)) l.Add(("", c.slot, default(ObjectType), c.kind, -1));
        foreach (var gear in GearSlots(world, player)) if (AISlotActs.Takes(act, gear.kind, gear.name)) l.Add(gear);
        if (AISlotActs.Takes(act, SlotKind.Upgrade)) { int up = UpgradeSlot(world, player); if (up >= 0) l.Add(("", up, default(ObjectType), SlotKind.Upgrade, -1)); }
        return l;
    }
    // the main bag's and the pouches' slots this act takes; the gear slots are not listed for it
    private static List<(int slot, SlotKind kind)> BagSlots(World world, Entity player, SlotAct act)
    {
        var l = new List<(int slot, SlotKind kind)>();
        if (AISlotActs.Takes(act, SlotKind.Hotbar) || AISlotActs.Takes(act, SlotKind.Bag))
            for (int i = MainStart(world, player), end = MainEnd(world, player); i < end; i++) if (AISlotActs.Takes(act, MainKind(i))) l.Add((i, MainKind(i)));
        if (AISlotActs.Takes(act, SlotKind.Pouch))
            foreach (var pouch in Pouches(world, player)) for (int i = pouch.start; i < pouch.end; i++) l.Add((i, SlotKind.Pouch));
        return l;
    }
    internal static bool Can(World world, Entity player, int slot, SlotAct act)
    {
        if (IsMain(world, player, slot)) return AISlotActs.Takes(act, MainKind(slot));
        if (IsPouch(world, player, slot)) return AISlotActs.Takes(act, SlotKind.Pouch);
        foreach (var gear in GearSlots(world, player)) if (gear.slot == slot) return AISlotActs.Takes(act, gear.kind, gear.name);
        return AISlotActs.Takes(act, slot >= 0 && slot == UpgradeSlot(world, player) ? SlotKind.Upgrade : SlotKind.Other);
    }
    // the head, chest, legs, necklace, ring and offhand slots of one preset, worn or not; empty when there is no such preset
    internal static List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> PresetSlots(World world, Entity player, int preset)
    {
        if (preset < 0 || preset >= PresetCount(world, player)) return new List<(string name, int slot, ObjectType type, SlotKind kind, int preset)>();
        var e = world.EntityManager.GetBuffer<EquipmentPresetsBuffer>(player, true)[preset].equipment;
        var kind = TryActivePreset(world, player, out int active) && active == preset ? SlotKind.Worn : SlotKind.SetSlot;
        var slots = new List<(string name, int slot, ObjectType type, SlotKind kind, int preset)>(PartCount);
        for (int i = 0; i < PartCount; i++) slots.Add(PartOf(e, i, kind, preset));
        return slots;
    }
    internal static bool TryActivePreset(World world, Entity player, out int preset)
    {
        preset = 0; var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<ActiveEquipmentPresetCD>(player)) return false;
        preset = em.GetComponentData<ActiveEquipmentPresetCD>(player).Value; return true;
    }
    internal static int ActivePreset(World world, Entity player) => TryActivePreset(world, player, out int preset) ? preset : 0;
    internal static int PresetCount(World world, Entity player)
    {
        var em = world.EntityManager;
        return em.Exists(player) && em.HasBuffer<EquipmentPresetsBuffer>(player) ? em.GetBuffer<EquipmentPresetsBuffer>(player, true).Length : 0;
    }

    private static SlotKind MainKind(int slot) => slot < 10 ? SlotKind.Hotbar : SlotKind.Bag;
    private const int PartCount = 7;
    private static (string name, int slot, ObjectType type, SlotKind kind, int preset) PartOf(in EquipmentCD e, int index, SlotKind kind, int preset)
    {
        switch (index)
        {
            case 0: return ("head", e.helmSlotIndex, ObjectType.Helm, kind, preset);
            case 1: return ("chest", e.breastSlotIndex, ObjectType.BreastArmor, kind, preset);
            case 2: return ("legs", e.pantsSlotIndex, ObjectType.PantsArmor, kind, preset);
            case 3: return ("necklace", e.necklaceSlotIndex, ObjectType.Necklace, kind, preset);
            case 4: return ("ring1", e.ring1SlotIndex, ObjectType.Ring, kind, preset);
            case 5: return ("ring2", e.ring2SlotIndex, ObjectType.Ring, kind, preset);
            case 6: return ("offhand", e.offHandIndex, ObjectType.Offhand, kind, preset);
            default: throw new System.ArgumentOutOfRangeException(nameof(index));
        }
    }
    // active: the worn preset, -1 when the slots are read from the player's own component
    private static EquipmentCD Equipment(World world, Entity player, out int active)
    {
        var em = world.EntityManager;
        if (TryActivePreset(world, player, out active) && active >= 0 && active < PresetCount(world, player))
            return em.GetBuffer<EquipmentPresetsBuffer>(player, true)[active].equipment;
        active = -1; return em.GetComponentData<EquipmentCD>(player);
    }
    private readonly struct GearSlotBuffer
    {
        // Armor alerts consume the list immediately on the main thread.
        private static readonly List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> _armorAlertScratch =
            new List<(string, int, ObjectType, SlotKind, int)>(12);
        private static readonly HashSet<int> _armorSeenScratch = new HashSet<int>();

        public readonly List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> Slots;
        private readonly HashSet<int> _seen;

        public GearSlotBuffer(bool armorOnly)
        {
            if (armorOnly)
            {
                Slots = _armorAlertScratch;
                _seen = _armorSeenScratch;
                Slots.Clear();
                _seen.Clear();
            }
            else
            {
                Slots = new List<(string, int, ObjectType, SlotKind, int)>();
                _seen = null;
            }
        }

        public void Add((string name, int slot, ObjectType type, SlotKind kind, int preset) s)
        {
            if (_seen != null)
            {
                // Even excluded slots take precedence over later presets.
                if (!_seen.Add(s.slot) && s.kind == SlotKind.SetSlot) return;
                if (!AISlotActs.Takes(SlotAct.ArmorAlert, s.kind, s.name)) return;
            }
            else if (s.kind == SlotKind.SetSlot)
            {
                for (int i = 0; i < Slots.Count; i++) if (Slots[i].slot == s.slot) return;
            }
            Slots.Add(s);
        }
    }

    private static List<(string name, int slot, ObjectType type, SlotKind kind, int preset)> GearSlots(World world, Entity player, bool armorOnly = false)
    {
        var buffer = new GearSlotBuffer(armorOnly);
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<EquipmentCD>(player)) return buffer.Slots;
        var e = Equipment(world, player, out int active);
        int n = PresetCount(world, player), inactive = n - (active >= 0 ? 1 : 0);
        for (int i = 0; i < PartCount; i++) buffer.Add(PartOf(e, i, SlotKind.Worn, active));
        if (armorOnly && inactive == 0) return buffer.Slots;
        buffer.Add(("bag", e.bagIndex, ObjectType.Bag, SlotKind.Pack, -1)); buffer.Add(("lantern", e.lanternIndex, ObjectType.Lantern, SlotKind.Pack, -1));
        for (int i = 0; i < 4; i++) buffer.Add((armorOnly ? "" : "pouch" + (i + 1), e.GetPouchSlotIndex(i), ObjectType.Pouch, SlotKind.PouchGear, -1));
        if (em.HasComponent<PetOwnerCD>(player)) buffer.Add(("pet", em.GetComponentData<PetOwnerCD>(player).SlotIndex, ObjectType.Pet, SlotKind.Pet, -1));
        if (em.HasComponent<VanitySlotsCD>(player))
        {
            var v = em.GetComponentData<VanitySlotsCD>(player);
            buffer.Add(("vanity_head", v.helmVanitySlotIndex, ObjectType.Helm, SlotKind.Vanity, -1)); buffer.Add(("vanity_chest", v.breastVanitySlotIndex, ObjectType.BreastArmor, SlotKind.Vanity, -1));
            buffer.Add(("vanity_legs", v.pantsVanitySlotIndex, ObjectType.PantsArmor, SlotKind.Vanity, -1));
        }
        for (int k = 0; k < n; k++)
        {
            if (k == active) continue;
            var other = em.GetBuffer<EquipmentPresetsBuffer>(player, true)[k].equipment;
            for (int i = 0; i < PartCount; i++) buffer.Add(PartOf(other, i, SlotKind.SetSlot, k));
        }
        return buffer.Slots;
    }

    internal static int MainStart(World world, Entity player)
    {
        var em = world.EntityManager;
        if (em.HasBuffer<InventoryBuffer>(player)) { var b = em.GetBuffer<InventoryBuffer>(player, true); if (b.Length > 0) return b[0].startIndex; }
        return 0;
    }
    internal static int MainEnd(World world, Entity player)
    {
        var em = world.EntityManager;
        return em.HasBuffer<ContainedObjectsBuffer>(player) ? AIBody.MainEnd(em, player, em.GetBuffer<ContainedObjectsBuffer>(player, true).Length) : 0;
    }
    internal static bool IsMain(World world, Entity player, int slot) => slot >= MainStart(world, player) && slot < MainEnd(world, player);
    // Each worn pouch owns a separate inventory (the InventoryBuffer whose extraInventorySizeSlot is the pouch's gear slot).
    // Its size follows the pouch item; an empty pouch slot gives 0.
    internal static List<(int pouch, int start, int end, int provider)> Pouches(World world, Entity player)
    {
        var l = new List<(int, int, int, int)>(); var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<EquipmentCD>(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return l;
        var e = Equipment(world, player, out _); var inventories = em.GetBuffer<InventoryBuffer>(player, true); int length = em.GetBuffer<ContainedObjectsBuffer>(player, true).Length;
        for (int p = 0; p < 4; p++)
        {
            int provider = e.GetPouchSlotIndex(p);
            for (int j = 1; j < inventories.Length; j++)
                if (inventories[j].extraInventorySizeSlot == provider)
                {
                    if (inventories[j].size > 0) l.Add((p, inventories[j].startIndex, math.min(length, inventories[j].startIndex + inventories[j].size), provider));
                    break;
                }
        }
        return l;
    }
    internal static bool IsPouch(World world, Entity player, int slot) => Pouches(world, player).Exists(x => slot >= x.start && slot < x.end);
    // A carried storage slot: the main inventory (hotbar + bag) or an active pouch inventory.
    internal static bool IsCarried(World world, Entity player, int slot) => Can(world, player, slot, SlotAct.FromBag);
    internal static List<int> CarriedSlots(World world, Entity player) => BagSlots(world, player, SlotAct.FromBag).ConvertAll(x => x.slot);
    // True when every carried slot (main bag including hotbar and worn pouches) reads non-empty; null when unreadable or truncated.
    internal static bool? CarriedBagFull(World world, Entity player)
    {
        if (world == null || !world.IsCreated) return null;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player) || !em.HasBuffer<InventoryBuffer>(player)) return null;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var inventories = em.GetBuffer<InventoryBuffer>(player, true);
        if (inventories.Length == 0) return null;
        var main = inventories[0];
        if (main.startIndex < 0 || main.size <= 0 || (long)main.startIndex + main.size > buf.Length) return null;
        bool hasEmpty = false;
        int mainEnd = main.startIndex + main.size;
        for (int i = main.startIndex; i < mainEnd; i++)
            if (buf[i].objectID == ObjectID.None) hasEmpty = true;
        if (em.HasComponent<EquipmentCD>(player))
        {
            var e = Equipment(world, player, out _);
            for (int p = 0; p < 4; p++)
            {
                int provider = e.GetPouchSlotIndex(p);
                for (int j = 1; j < inventories.Length; j++)
                {
                    if (inventories[j].extraInventorySizeSlot == provider)
                    {
                        var inv = inventories[j];
                        if (inv.size < 0) return null;
                        if (inv.size > 0)
                        {
                            if (inv.startIndex < 0 || (long)inv.startIndex + inv.size > buf.Length) return null;
                            int pouchEnd = inv.startIndex + inv.size;
                            for (int i = inv.startIndex; i < pouchEnd; i++)
                                if (buf[i].objectID == ObjectID.None) hasEmpty = true;
                        }
                        break;
                    }
                }
            }
        }
        return !hasEmpty;
    }
    internal static int UpgradeSlot(World world, Entity entity)
    {
        var em = world.EntityManager;
        return em.Exists(entity) && em.HasComponent<UpgradeSlotCD>(entity) ? em.GetComponentData<UpgradeSlotCD>(entity).slotIndex : -1;
    }
    // End index of the inventory that holds `slot` in `entity` (MoveAmount's endIndex); main uses MainEnd.
    internal static int InventoryEnd(World world, Entity entity, int slot)
    {
        var em = world.EntityManager; if (!em.HasBuffer<InventoryBuffer>(entity)) return -1;
        var inventories = em.GetBuffer<InventoryBuffer>(entity, true);
        for (int j = 0; j < inventories.Length; j++)
            if (slot >= inventories[j].startIndex && slot < inventories[j].startIndex + inventories[j].size)
                return j == 0 && em.HasComponent<EquipmentCD>(entity) ? MainEnd(world, entity) : inventories[j].startIndex + inventories[j].size;
        return Can(world, entity, slot, SlotAct.Single) ? slot + 1 : -1;
    }
    internal static string SlotName(World world, Entity player, int slot)
    {
        if (IsMain(world, player, slot)) return slot < 10 ? "핫바 " + slot : "가방 " + slot;
        foreach (var pouch in Pouches(world, player)) if (slot >= pouch.start && slot < pouch.end) return $"파우치{pouch.pouch + 1} 칸 {slot}";
        foreach (var gear in SlotsFor(world, player, SlotAct.OnBody)) if (gear.slot == slot) return gear.kind == SlotKind.SetSlot ? GearParts.SlotWords(AIGearSets.NameOf(gear.preset), gear.preset, gear.name) : "착용 " + gear.name;
        return "슬롯 " + slot;
    }
    internal static string SlotNameShape(World world, Entity player, int slot)
    {
        if (IsMain(world, player, slot)) return slot < 10 ? "핫바 #" : "가방 #";
        if (IsPouch(world, player, slot)) return "파우치# 칸 #";
        foreach (var gear in SlotsFor(world, player, SlotAct.OnBody)) if (gear.slot == slot)
            return gear.kind == SlotKind.SetSlot ? "안 입은 세팅 " + (GearParts.Ring(gear.name) ? "반지#" : GearParts.Name(gear.name)) : "착용 " + (gear.name == "ring1" || gear.name == "ring2" ? "ring#" : gear.name);
        return "슬롯 #";
    }
}
