// 목표 수 규칙 (2026-11-12, goalcount-design.md 3-1): the world side of AIGoalCount.Have — one collector the program's
// completion (AIGoals) and the craft side's plan walk (P1) both call, so the two always count the same.
//  - bag: the player's whole buffer (AICraft.PlayerItems, any variation), each slot marked worn gear (SlotAct.OnBody),
//    broken (PlayerController.ItemIsBroken) and cursor (CraftingCD.outputSlotIndex).
//  - craft chests: the chests a craft button takes from (AICraft.ChestMaterialCount = the CraftChests set), so
//    Have.Material equals AICraft.MaterialCount.
//  - completion chests (2단계, goalcount-chests.on): not collected yet — the switch waits for the craft side's take
//    insertion before give / drop / place (design 3-3, 7-3); until then the list is empty and a total step counts the bag.
using System.Collections.Generic;
using Unity.Entities;

public static class AIGoalCountSources
{
    public static List<AIGoalCount.BagItem> Bag(World server, Entity player, ObjectID id)
    {
        var res = new List<AIGoalCount.BagItem>();
        if (server == null || id == ObjectID.None) return res;
        var em = server.EntityManager;
        if (!em.Exists(player)) return res;
        int cursor = em.HasComponent<CraftingCD>(player) ? em.GetComponentData<CraftingCD>(player).outputSlotIndex : -1;
        var gear = new HashSet<int>();
        foreach (var g in AIInventory.SlotsFor(server, player, SlotAct.OnBody)) gear.Add(g.slot);
        foreach (var x in AICraft.PlayerItems(server, player, id))
            res.Add(new AIGoalCount.BagItem
            {
                Slot = x.slot, Amount = AIInventory.Quantity(x.item), Variation = x.item.variation,
                Broken = PlayerController.ItemIsBroken(x.item.objectData), Gear = gear.Contains(x.slot), Cursor = x.slot == cursor,
            });
        return res;
    }

    // station: the craft station whose chests a craft would use (Entity.Null: the chests around the body).
    // material false (검수 1 S7): the completion count only — the craft chests' query (an entity query, a distance per chest
    // and a sort) is skipped and Material is the bag's share alone; the completion never reads Material.
    public static AIGoalCount.HaveResult Have(World server, Entity player, ObjectID id, Entity station = default, bool material = true)
    {
        var craftChests = new List<int>();
        if (material && server != null && id != ObjectID.None && server.EntityManager.Exists(player))
            craftChests.Add(AICraft.ChestMaterialCount(server, player, station, id));
        return AIGoalCount.Have(Bag(server, player, id), new List<AIGoalCount.ChestCount>(), craftChests, AITestSwitches.GoalCountChests);
    }

    public static int Total(World server, Entity player, ObjectID id) => Have(server, player, id, default, false).Total;

    // the current character's server world and player (AIGoals.ClearGoal has no world argument)
    public static bool Current(out World server, out Entity player)
    {
        server = null; player = Entity.Null;
        try
        {
            server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            if (server == null || !server.IsCreated || AIAgent.Cur == null) return false;
            player = AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur);
            return player != Entity.Null && server.EntityManager.Exists(player);
        }
        catch { return false; }
    }
}
