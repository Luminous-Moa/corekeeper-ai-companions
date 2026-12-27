// AIMaintenance.Reinforce — the gear a reinforcement of all takes, the report's reinforce_options, and what a batch over several pieces needs.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIMaintenance
{
    private static readonly string[] ReinforceWorn = { "head", "chest", "legs", "offhand" };

    // The gear all:true reinforces and the report offers, in that order: the weapons the body would fight with, the pick it would mine
    // with, the worn armor and offhand; none already above its maximum durability.
    private static List<MaintSlotRank> ReinforceTargets(World world, Entity player, out bool readFailed)
    {
        readFailed = false;
        int melee = AICombatArms.Pick(world, player, null, null, UnityEngine.Time.realtimeSinceStartup, out _, out _, out _);
        int ranged = AICombatArms.PickRangedQuiet(world, player, -1);
        AIBody.CanHoldAt(world, player, true, out _, out _, out int pick);
        var gear = AIInventory.SlotsFor(world, player, SlotAct.Wear);
        var worn = new List<int>();
        foreach (string name in ReinforceWorn) foreach (var g in gear) if (g.name == name) worn.Add(g.slot);
        var list = new List<MaintSlotRank>();
        foreach (int slot in AIReinforceOptions.Order(melee, ranged, pick, worn))
        {
            bool ok = TryCheckRepairSlot(world, player, slot, "reinforce", out var item, out _, out int max, out bool rf, out _);
            if (rf) { readFailed = true; continue; }
            if (!ok || !AIReinforceOptions.Wanted(item.amount, max)) continue;
            list.Add(new MaintSlotRank { Slot = slot, ItemId = item.objectID.ToString(), Id = (int)item.objectID, Variation = item.variation, AuxDataIndex = item.auxDataIndex, Amount = item.amount, MaxDurability = max });
        }
        return list;
    }

    // The pieces an in-place goal picks from when it names no slot.
    private static List<MaintSlotRank> QueueRanks(World world, Entity player, string mode, out bool readFailed)
        => mode == "reinforce" ? ReinforceTargets(world, player, out readFailed) : CollectRepairRanks(world, player, out readFailed);

    // null: at least one of the named slots can be repaired / reinforced.
    private static string CheckBatchSlots(World world, Entity player, int[] slots, string mode)
    {
        if (slots.Length == 0 || slots.Length > 64) return "정비 slots는 1..64개의 중복 없는 0 이상 정수 배열이어야 함";
        int fullCount = 0, readFailCount = 0;
        for (int i = 0; i < slots.Length; i++)
        {
            if (TryCheckRepairSlot(world, player, slots[i], mode, out _, out _, out _, out bool rf, out bool full)) return null;
            if (rf) readFailCount++;
            else if (full) fullCount++;
        }
        string word = AIMaintenanceRules.ModeWord(mode);
        if (readFailCount > 0) return $"지정한 {word} 슬롯의 장비·게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
        if (fullCount == slots.Length) return $"지정한 {word} 슬롯의 장비가 모두 이미 " + (mode == "reinforce" ? "최대로 강화됨" : "최대 내구도임");
        return $"지정한 slots에 {word} 가능한 장비가 없음";
    }
    private static string CheckReinforceBatch(World world, Entity player, ObjectID item, int[] slots, bool all)
    {
        if (!all) return CheckBatchSlots(world, player, slots, "reinforce");
        var targets = ReinforceTargets(world, player, out bool readFailed);
        if (AIMaintenanceScript.QueueOrder("reinforce", targets, item != ObjectID.None ? item.ToString() : "", explicitTarget: false).Count > 0) return null;
        return readFailed ? "강화 대상 장비의 게임 DB를 읽지 못함 — 잠시 뒤 다시 시도" : AIMaintenanceRules.NoReinforceTargetWords;
    }

    // ---------------------------------------------------------------- the report's reinforce_options

    // The pieces of ReinforceTargets whose materials can all be had, each judged by itself: only in the main base or with the repair
    // station in view, and not in a fight.
    internal static List<ReinforcePieceFact> GatherReinforceOptions(World world, Entity player, ReportFacts f)
    {
        var pieces = new List<ReinforcePieceFact>();
        using (AIFrameProf.S("rg.reinforce"))
        {
            try
            {
                if (f.LiveRepairStation == Entity.Null || AIBrain.InCombatNow || AIBrain.CombatModeOn) return pieces;
                if (!AIBasePlanPlace.InMain(AIBody.TileOf(f.O.pos)) && !AIVision.CanSee(f.O.pos, f.LiveRepairTile)) return pieces;
                var targets = ReinforceTargets(world, player, out bool readFailed);
                if (readFailed) AIPlayerSpikeMod.LogError("maintenance: reinforce options leave out gear that could not be read");
                if (targets.Count == 0) return pieces;
                var near = AICraft.CraftChests(world, player, f.LiveRepairStation);
                var stock = new Dictionary<ObjectID, (int bag, int share)>();
                foreach (var t in targets)
                {
                    try
                    {
                        var piece = ReinforcePiece(world, player, f, t, near, stock);
                        if (piece != null) pieces.Add(piece);
                    }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: reinforce option read failed for " + t.ItemId, e); }
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: reinforce options failed", e); pieces.Clear(); }
        }
        return pieces;
    }
    // null: a material cannot be had, or the cost is not read. near: the chests the station draws from; stock: what I may use of each
    // material (my part of the bag; those chests and the shared ones a walk may take from), counted once a report.
    private static ReinforcePieceFact ReinforcePiece(World world, Entity player, ReportFacts f, MaintSlotRank t, List<Entity> near, Dictionary<ObjectID, (int bag, int share)> stock)
    {
        if (!AIInventory.Read(world, player, t.Slot, out var item)) return null;
        var request = new MaintenanceRequest { Mode = "reinforce", World = world, Player = player, SourceSlot = t.Slot, BeforeItem = item, Station = f.LiveRepairStation, Tile = f.LiveRepairTile, NearChests = near };
        if (!ReadCosts(world, player, f.LiveRepairStation, "reinforce", item, request, out string why))
        {
            AIPlayerSpikeMod.LogError($"maintenance: reinforce cost of {t.ItemId} not read: {why}");
            return null;
        }
        var piece = new ReinforcePieceFact
        {
            ItemId = t.ItemId, Slot = t.Slot, Amount = t.Amount, Max = t.MaxDurability,
            Worn = !AIInventory.IsCarried(world, player, t.Slot), Held = f.O.equippedSlot == t.Slot,
        };
        foreach (var cost in request.Costs)
        {
            if (!stock.TryGetValue(cost.Item, out var have))
            {
                CountStock(world, f.LiveRepairStation, player, request, cost, always: true);
                have = (cost.Stock.BagMine, cost.Stock.NearMine + PlanFetch(world, player, request, cost, 1, f.LiveRepairTile, AIBody.TileOf(f.O.pos)).Plan.Total);
                stock[cost.Item] = have;
            }
            if (!AIReinforceOptions.CanGet(cost.Needed, have.bag, have.share)) return null;
            piece.Costs.Add(new BuildMatFact { ItemId = cost.Item.ToString(), Need = cost.Needed, Bag = have.bag, Shared = have.share });
        }
        if (!piece.Worn && AIGearState.RoleOf(item) != GearRole.Pick && AIVitals.WeaponData(world, item.objectID, out int damage, out _, item.variation)) piece.Damage = damage;
        return piece;
    }

    // ---------------------------------------------------------------- a batch's materials

    // What the pieces a goal still has to do cost, this request's included: the ScrapPart of a repair, every item of a batch
    // reinforcement; null for a reinforcement of one piece. read: the later pieces' costs already read in this judgement, by their pin.
    private static Dictionary<ObjectID, int> QueueNeeds(World world, Entity player, State s, MaintenanceRequest request, Dictionary<SlotPin, MaintenanceRequest> read)
    {
        bool reinforce = request.Mode == "reinforce";
        var rg = s.RepairGoal != null && s.RepairGoal.IsBatch && s.RepairGoal.GoalRev == AIGoals.GoalRevision ? s.RepairGoal : null;
        if (reinforce && rg == null) return null;
        var needs = new Dictionary<ObjectID, int>();
        if (!reinforce) needs[ObjectID.ScrapPart] = 0;
        void Add(MaintenanceRequest r)
        {
            foreach (var c in r.Costs)
            {
                if (!reinforce && c.Item != ObjectID.ScrapPart) continue;
                needs.TryGetValue(c.Item, out int n);
                needs[c.Item] = n + c.Needed;
            }
        }
        Add(request);
        if (rg == null) return needs;
        for (int qi = rg.Cursor + 1; qi < rg.Queue.Count; qi++)
        {
            var qpin = rg.Queue[qi];
            if (qpin.Pin.Out || !AIInventory.Read(world, player, qpin.Slot, out var qitem) || !qpin.Matches(qitem.objectID.ToString(), qitem.variation, qitem.auxDataIndex))
                continue;
            if (!read.TryGetValue(qpin.Pin, out var qreq))
            {
                qreq = new MaintenanceRequest { Mode = request.Mode, World = world, Player = player, SourceSlot = qpin.Slot, BeforeItem = qitem, Station = request.Station, Tile = request.Tile };
                if (!ReadCosts(world, player, request.Station, request.Mode, qitem, qreq, out _)) continue;
                read[qpin.Pin] = qreq;
            }
            Add(qreq);
        }
        return needs;
    }
    // ReadUsableCosts for a piece whose costs were read already in this judgement; nearChests: the station's chests, when read too.
    private static void UseReadCosts(World world, Entity player, MaintenanceRequest request, MaintenanceRequest read, List<Entity> nearChests)
    {
        request.BeforeAmount = read.BeforeAmount; request.ExpectedAmount = read.ExpectedAmount; request.NearChests = nearChests;
        foreach (var cost in read.Costs) { CountStock(world, request.Station, player, request, cost); request.Costs.Add(cost); }
    }
    // DepositFirstFact over the needs of a whole queue, looked at before its first piece while a deposit can go in front.
    private static FailureReasonFact? QueueDepositFirst(World world, Entity player, Dictionary<ObjectID, int> needs, string mode, out string item)
    {
        var bag = Main(world, player);
        foreach (var need in needs)
        {
            item = need.Key.ToString();
            bag.TryGetValue(need.Key, out int have);
            var fact = DepositFirstFor(item, need.Value, have, Math.Min(have, AIShare.OwedCount(item)), mode);
            if (fact.HasValue) return fact;
        }
        item = "";
        return null;
    }
    // The materials of a request the bag, the station's chests and the farther ones together do not give, by how many; "" when none lacks.
    private static string StillLacking(MaintenanceRequest request, out List<string> items)
    {
        var lack = new List<string>();
        items = new List<string>();
        foreach (var c in request.Costs)
        {
            if (!c.ToGet) continue;
            items.Add(c.Item.ToString());
            lack.Add(AIRepairFacts.LackWords(c.Item.ToString(), c.Needed, c.Stock, out _, c.FarTotal));
        }
        return string.Join(", ", lack);
    }
    // Leaves the current piece out of a batch reinforcement, with the materials still to be got and what else keeps them from being had.
    private static void LeaveOutShort(GoalRepairState rg, MaintenanceRequest request, ChestBlock block)
    {
        string why = StillLacking(request, out var items);
        if (block.Kind != StepWhy.MaterialShort) why += (why == "" ? "" : " — ") + block.Words;
        rg.SkipCurrentShort(why, block.Kind, items);
    }
}
