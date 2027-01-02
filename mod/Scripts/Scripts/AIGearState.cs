// AIGearState — reads the durability of the AI's mining tools and melee weapons for the words and triggers of
// Core/AIGearWear (2026-11-08 장비 상태; work/2026-11/2026-11-08-목표계층-선택지정리/equipment-state.md).
// Max durability: DurabilityCD.maxDurability of the item's prefab (PugDatabase.TryGetComponent, as InventorySlotUI does for
// the bar). A stackable item or one without DurabilityCD has no durability (PlayerController.ItemIsBroken's rule).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static class AIGearState
{
    public static int MaxDurability(ContainedObjectsBuffer x)
    {
        if (x.objectID == ObjectID.None) return 0;
        try
        {
            ObjectInfo info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
            if (info == null || info.isStackable) return 0;
            return PugDatabase.TryGetComponent<DurabilityCD>(new ObjectDataCD { objectID = x.objectID, variation = x.variation, amount = 1 }, out var d) ? Math.Max(0, d.maxDurability) : 0;
        }
        catch { return 0; }
    }

    public static GearRole RoleOf(ContainedObjectsBuffer x)
    {
        if (x.objectID == ObjectID.None) return GearRole.None;
        ObjectInfo info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
        if (info == null) return GearRole.None;
        string t = info.objectType.ToString();
        if (AIHandCapabilities.IsMiningWeaponId(x.objectID.ToString())) return GearRole.MiningWeapon;   // 가방상자 실기결함 9
        if (AIHandCapabilities.IsMiningTool(t)) return GearRole.Pick;
        if (t == "MeleeWeapon") return GearRole.Melee;
        return GearRole.None;
    }

    // The words for one slot's state, or null when its amount is only a count (stack) or means nothing to say: a durability
    // item gets AIGearWear.StateText, a fillable item (watering can, FullnessCD) its fill.
    public static string SlotState(ContainedObjectsBuffer x)
    {
        int max = MaxDurability(x);
        return max > 0 ? AIGearWear.StateText(x.amount, max, RoleOf(x)) : Fill(x);
    }
    public static string SlotStateShape(ContainedObjectsBuffer x)
    {
        int max = MaxDurability(x);
        return max > 0 ? AIGearWear.StateShape(x.amount, max, RoleOf(x)) : (MaxFullness(x) > 0 ? "채움 #/#" : null);
    }
    // a fillable item's fill (watering can, FullnessCD), else null
    private static string Fill(ContainedObjectsBuffer x)
    {
        int max = MaxFullness(x);
        return max > 0 ? $"채움 {x.amount}/{max}" : null;
    }
    // a fillable item's most fill (FullnessCD), 0 when it has none
    public static int MaxFullness(ContainedObjectsBuffer x)
    {
        try
        {
            if (x.objectID != ObjectID.None && PugDatabase.TryGetComponent<FullnessCD>(new ObjectDataCD { objectID = x.objectID, variation = x.variation, amount = 1 }, out var f) && f.maxFullness > 0)
                return f.maxFullness;
        }
        catch { }
        return 0;
    }
    private static string ItemId(ContainedObjectsBuffer x) => x.objectID.ToString();
    // the report's bag_slots row of one slot: the state values (durability, else fill; the words are AIReportStock.SlotState's)
    public static StockBagSlotFact BagSlot(int slot, ContainedObjectsBuffer x, int count, bool usable = false)
    {
        int max = MaxDurability(x);
        return new StockBagSlotFact { Slot = slot, Item = ItemId(x), Variation = x.variation, Amount = x.amount, MaxDurability = max, MaxFullness = max > 0 ? 0 : MaxFullness(x), Count = count, Usable = usable };
    }
    // one worn slot as a value: the state values and the wear's role (the words are AIReportStock.WornText's, as SlotState says them)
    public static StockWornSlotFact WornSlot(string name, int slot, ContainedObjectsBuffer x, int count)
    {
        int max = MaxDurability(x);
        return new StockWornSlotFact { Name = name, Slot = slot, Item = ItemId(x), Variation = x.variation, Amount = x.amount, MaxDurability = max, MaxFullness = max > 0 ? 0 : MaxFullness(x), Role = max > 0 ? RoleOf(x) : GearRole.None, Count = count };
    }

    // Gear reads run on the main thread.
    private static readonly HashSet<int> _armorScratch = new HashSet<int>();

    public static bool TryRead(World world, Entity player, out List<GearItem> list)
    {
        list = null;
        return TryReadInto(world, player, ref list, includeDamage: true);
    }

    public static bool TryReadInto(World world, Entity player, List<GearItem> result, bool includeDamage = true)
    {
        result.Clear();
        return TryReadInto(world, player, ref result, includeDamage);
    }

    private static bool TryReadInto(World world, Entity player, ref List<GearItem> result, bool includeDamage)
    {
        if (world == null || !world.IsCreated) return false;
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        if (result == null) result = new List<GearItem>();
        int held = em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).equippedSlotIndex : -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var armor = _armorScratch;
        armor.Clear();
        foreach (var s in AIInventory.SlotsFor(world, player, SlotAct.ArmorAlert)) armor.Add(s.slot);
        for (int i = 0; i < buf.Length; i++)
        {
            var x = buf[i];
            if (x.objectID == ObjectID.None) continue;
            int max = MaxDurability(x);
            if (max <= 0) continue;
            var role = armor.Contains(i) ? (x.objectID == ObjectID.None ? GearRole.None : GearRole.Armor) : RoleOf(x);
            if (role == GearRole.None) continue;
            int mine = 0, hit = 0;
            if (includeDamage)
            {
                try { if (role != GearRole.Melee && role != GearRole.Armor && AITunnel.KnownBonus(world, x.objectID, x.variation, out int bonus, out _)) mine = AIHandCapabilities.Gross(AIMiningData.Bare, bonus); } catch { }
                try { if (role != GearRole.Pick && role != GearRole.Armor && AIVitals.WeaponData(world, x.objectID, out int dmg, out _, x.variation)) hit = AIGearWear.WeaponDamage(dmg, x.amount, max); } catch { }
            }
            string name = AIExpedition.ItemName(x.objectID);
            result.Add(new GearItem(i, name, x.variation, role, x.amount, max, i == held, mine, hit));
        }
        return true;
    }

    // Every mining tool and melee weapon with durability in the player's buffer (hotbar, bag, pouches), the held one marked;
    // 공용생활 6-2 (커밋 10): and the armor worn in the head / chest / legs slots (vanity not; spare armor in the bag not) as
    // GearRole.Armor. RoleOf is not changed, so SlotState's words stay as they were.
    public static List<GearItem> Read(World world, Entity player)
    {
        try { return TryRead(world, player, out var list) ? list : new List<GearItem>(); }
        catch { return new List<GearItem>(); }
    }
}
