// Salvage and station take-back paths for AIMaintenance.
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AIMaintenance
{
    // ================================================================== salvage (분해, 2026-11-11)
    // The game's salvage (decompiled game code): the station is an inventory of its own
    // (SalvageAndRepairUI: 2×3 slots; SalvageAndRepairStation.Use opens it as the active crafting handler). The player puts
    // items into it and the button posts ONE inventory change, the SalvageAll of Create.cs:510-521 with (station, player,
    // playerPos, start, size) (SalvageAndRepairUI.Salvage → InventoryHandler.SalvageAll :453-460), which the server runs as
    // InventoryUtility.SalvageAll (:1205-1247; InventoryUpdateSystem.cs:964): every salvageable item in that slot range is
    // destroyed, the player gets ScrapPart (sum) and a part of each item's recipe materials (TrySalvageObject :1267-1345).
    // Not the CraftAction family of repair: a normal MoveAmount into the station, then that inventory change.
    // The AI's request is narrower than the button on purpose: the range is the ONE station slot it put its item into
    // (start = that slot, size = 1), so nothing another player left in the station is ever salvaged with it. The station must
    // carry a RandomCD: without it the server destroys the item first and then gives nothing (:1280-1292).
    //
    // 검수 뒤 보강 (2026-11-11): what one run does next is AIMaintenanceRules.SalvageNext (the skill and the observer both);
    // a goal gets ONE salvage request (SalvageEnd: after it is posted the goal never puts or posts again, and it ends as
    // completed only by the seen change, else closed as it is); the exact item is fixed when the goal is set (SalvagePin);
    // the results must fit the bag before anything is posted; the last usable pick / weapon is refused; an item left in
    // the station is offered back to the bag when the current goal is not its salvage.
    internal sealed class SalvageEnd
    {
        public AIGoal Goal;
        public int Stage;      // 0 = the request is posted, result not seen yet; 1 = done (item gone + ScrapPart up); 2 = processed, result not fully confirmed
        public string Fact = "";
        public string FactShape = "";
        public string Where = "";   // the station of the request (L2: the same goal set again takes the request over)
        public int Slot = -1;       // the bag slot the request's item was put from
    }
    internal sealed class SalvagePin
    {
        public AIGoal Goal;
        public SlotPin Pin;          // the goal's piece (null: the goal's slot did not hold the goal's item)
        public InventoryStamp Stamp; // its exact values when the goal was set
        public bool Known => Stamp.Id != 0;   // it was read in the bag then
    }
    internal static bool IsBatchSalvage(AIGoal g)
        => g != null && g.kind == GoalKind.Maintenance && g.mode == "salvage"
            && (g.from == "unused" || (g.slots != null && g.slots.Length > 0));
    private static AIGoal SalvageGoal()
    {
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Maintenance || g.mode != "salvage") return null;
        if (IsBatchSalvage(g)) return g;
        return g.item != ObjectID.None && g.slot >= 0 ? g : null;
    }
    // The piece the goal salvages now: its item, its slot now, its pin (null: none) and its exact values when the goal took it.
    private static bool ActiveSalvageTarget(
        State s, AIGoal g,
        out string itemName, out int slot,
        out bool pinKnown, out InventoryStamp pinStamp, out SlotPin pin)
    {
        itemName = ""; slot = -1; pinKnown = false; pinStamp = default; pin = null;
        if (g == null) return false;
        if (IsBatchSalvage(g))
        {
            var sg = s.SalvageGoal;
            if (sg == null || sg.GoalRev != AIGoals.GoalRevision || !sg.HasCurrent) return false;
            var at = sg.CurrentPin;
            itemName = at.ItemId;
            slot = at.Slot;
            pin = at.Pin;
            pinKnown = at.Stamp.Id != 0;
            pinStamp = at.Stamp;
            return slot >= 0 && !string.IsNullOrEmpty(itemName);
        }
        itemName = g.item != ObjectID.None ? g.item.ToString() : "";
        var single = s.SalvagePinned;
        if (single != null && ReferenceEquals(single.Goal, g)) { pin = single.Pin; pinKnown = single.Known; pinStamp = single.Stamp; }
        slot = pin != null ? pin.Slot : g.slot;
        return slot >= 0 && !string.IsNullOrEmpty(itemName);
    }
    private static SalvageEnd EndedFor(State s, AIGoal g) => g != null && s.SalvageEnded != null && ReferenceEquals(s.SalvageEnded.Goal, g) ? s.SalvageEnded : null;
    // The piece a goal means by a slot number: the one the plan step was pinned to, else the one in that slot now; with its exact values now (none once it
    // left the bag). AIInventory.WatchSlots runs before it: a pin made here takes no move that was made before
    private static SalvageBatchPin PinAt(World world, Entity player, int shown, List<SlotPin> pins)
    {
        var pin = AISlotPins.Of(pins, shown);
        if (pin != null && pin.Id != 0)
            return new SalvageBatchPin(pin, !pin.Out && AIInventory.Read(world, player, pin.Slot, out var held) ? AIInventory.Stamp(held) : default);
        return AIInventory.Read(world, player, shown, out var now) && now.objectID != ObjectID.None
            ? new SalvageBatchPin(shown, now.objectID.ToString(), AIInventory.Stamp(now))
            : new SalvageBatchPin(shown, "", default(InventoryStamp));
    }
    // The bag changed (AIInventory.WatchSlots): every pin this member's goals hold follows its piece.
    internal static void FollowPins(SlotLook look)
    {
        if (AIAgent.Cur == null || !States.TryGetValue(AIAgent.Cur, out var s)) return;
        s.SalvagePinned?.Pin?.Follow(look);
        s.Salvage?.Request?.Pin?.Follow(look);
        s.Repair?.Request?.Pin?.Follow(look);
        if (s.SalvageGoal != null)
        {
            for (int i = 0; i < s.SalvageGoal.Queue.Count; i++) s.SalvageGoal.Queue[i].Pin?.Follow(look);
            for (int i = 0; i < s.SalvageGoal.Carried.Count; i++) s.SalvageGoal.Carried[i].Pin?.Follow(look);
        }
        if (s.RepairGoal != null) for (int i = 0; i < s.RepairGoal.Queue.Count; i++) s.RepairGoal.Queue[i].Pin?.Follow(look);
    }
    // the piece of that pin was put into the station by this member and its record is still open
    internal static bool InStation(SlotPin pin)
        => pin != null && AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s) && s.Salvage != null && s.Salvage.PutConfirmed && pin.Same(s.Salvage.Request.Pin);
    // The numbers a report shows for the goal: of a salvage, the slots its pieces are in now (of a list, the ones still to do), none for a piece that left the bag; else the goal's own.
    internal static (int slot, int[] slots) SlotsShown(AIGoal g)
    {
        if (g == null) return (-1, null);
        if (g.kind != GoalKind.Maintenance || g.mode != "salvage" || AIAgent.Cur == null || !States.TryGetValue(AIAgent.Cur, out var s)) return (g.slot, g.slots);
        if (!IsBatchSalvage(g))
        {
            var pin = s.SalvagePinned != null && ReferenceEquals(s.SalvagePinned.Goal, g) ? s.SalvagePinned.Pin : null;
            return (pin == null ? g.slot : pin.Out ? -1 : pin.Slot, g.slots);
        }
        var sg = s.SalvageGoal;
        if (g.slots == null || sg == null || sg.GoalRev != AIGoals.GoalRevision) return (g.slot, g.slots);
        var left = new List<int>();
        for (int i = sg.Cursor; i < sg.Queue.Count; i++) if (!sg.Queue[i].Pin.Out) left.Add(sg.Queue[i].Slot);
        return (g.slot, left.ToArray());
    }
    // AIGoals.SetGoal: the piece this goal salvages is fixed (AIMaintenanceRules.SalvagePinned). pins: the plan step's (null: none).
    public static void PinSalvage(World world, Entity player, AIGoal g, List<SlotPin> pins = null)
    {
        AIInventory.WatchSlots(world, player);
        if (g == null || g.mode != "salvage" || IsBatchSalvage(g)) return;
        var s = Sync(world, player);
        var pin = new SalvagePin { Goal = g };
        var at = PinAt(world, player, g.slot, pins);
        var put = s.Salvage != null && s.Salvage.PutConfirmed ? s.Salvage.Request : null;
        if (g.item != ObjectID.None && at.ItemId == g.item.ToString()) { pin.Pin = at.Pin; pin.Stamp = at.Stamp; }
        // the goal names the slot its item was put into the station from: that very piece, wherever it is taken back to
        else if (put?.Pin != null && put.Pin.Out && put.BeforeItem.objectID == g.item && put.SourceSlot == g.slot) pin.Pin = put.Pin.As(g.slot);
        AISlotPins.Keep(pins, pin.Pin);
        s.SalvagePinned = pin;
        // 검수(2026-11-15) L2: the same goal set again while this character's request for the old one is out and not settled
        // takes that request over — its result completes or closes this goal, and this goal never posts again
        var e = s.SalvageEnded;
        if (e != null && e.Goal != null && !ReferenceEquals(e.Goal, g)
            && AIMaintenanceRules.SalvageTakesOver(e.Stage == 0, e.Goal.item == g.item && e.Slot == (pin.Pin?.Slot ?? g.slot), AIMaintenanceRules.WhereMatches(g.where, e.Where), pin.Known))
            e.Goal = g;
    }
    private static string PinWhy(State s, AIGoal g, ContainedObjectsBuffer item)
    {
        bool known = ActiveSalvageTarget(s, g, out _, out _, out bool pinKnown, out var stamp, out SlotPin pin) && pinKnown;
        bool left = pin != null && pin.Out;
        return AIMaintenanceRules.SalvagePinned(known || left, known && !left && stamp.Exact(AIInventory.Stamp(item)));
    }
    // AIGoals.CheckDone: this goal's one salvage request was processed and the result was not fully seen — the goal is
    // closed as it is (not completed), with the fact for the report.
    public static bool SalvageUnconfirmed(World world, Entity player, AIGoal g, out string fact)
    {
        fact = "";
        var s = Sync(world, player); ObservePending(world, player, s);
        var ended = EndedFor(s, g);
        if (ended == null || ended.Stage != 2) return false;
        fact = ended.Fact; return true;
    }
    // 분해대 되찾기 자동 (2026-11-25): the put item is taken back by the code (AutoTake below) unless a salvage goal of that
    // item and slot takes it up; the record's last verdict words (AutoNote) say why it still sits there
    private static string SalvageText(Pending p) => AIReportGear.RenderSalvage(SnapshotOf(p, "salvage"));
    // A posted salvage step (the put, the salvage or the take back) the server has not shown as processed yet: nothing else is posted meanwhile.
    private static string SalvageInFlight(World world, Entity player, State s)
    {
        var p = s.Salvage;
        if (p == null || !p.Posted || QueueReady(world, player, p, false) == null) return null;
        return SalvageText(p) + "; 게시한 분해 요청 처리 확인 전 새 정비 없음";
    }
    private static string SalvageBarrier(World world, Entity player, Pending p, AIInventoryMove move)
    {
        if (p == null || !p.Posted || QueueReady(world, player, p, false) == null) return null;
        return Touches(move, player, p.Request.SourceSlot) || Touches(move, p.Request.Station, p.Request.InputSlot) || p.TakeMove != null && Touches(move, player, p.TakeMove.to)
            ? "자기 분해 요청 처리 미확인; 해당 정확 슬롯 교환/이동 대기" : null;
    }

    // The goal's item in the goal's slot, in a bag / pouch slot that is neither worn, nor the hand, nor the pick / weapon this
    // character works with (AIInventory.TryChosenHand), not its last usable pick / weapon, of a kind the game salvages.
    private static string SalvageSlot(World world, Entity player, int slot, string goalItem, int goalSlot, out ContainedObjectsBuffer item)
    {
        item = default; LastFailShape = null;
        bool chosen = AIInventory.TryChosenHand(world, player, true, out int pick, out _, out _) && pick == slot || AIInventory.TryChosenHand(world, player, false, out int weapon, out _, out _) && weapon == slot;
        string place = AIMaintenanceRules.SalvagePlace(AIInventory.IsCarried(world, player, slot), AIInventory.Can(world, player, slot, SlotAct.Wear), slot == AIInventory.HeldSlot(world, player), chosen);
        if (place != null) return place;
        if (!AIInventory.Read(world, player, slot, out item)) return "분해할 가방 칸을 읽을 수 없음";
        string target = AIMaintenanceRules.SalvageTarget(goalItem, goalSlot, item.objectID.ToString(), slot, out string targetShape); if (target != null) { LastFailShape = targetShape; return target; }
        string last = LastTool(world, player, slot, item); if (last != null) return last;
        return SalvageKind(world, item);
    }
    // 검수 3절: with or without a hold record, the last not-broken pick (mining tool) or weapon the character carries stays.
    private static string LastTool(World world, Entity player, int slot, ContainedObjectsBuffer item)
    {
        var info = AIInventory.Info(item); if (info == null) return null;
        bool mines = AIHandCapabilities.Mines(info.objectType.ToString(), item.objectID.ToString()), weapon = AIHandCapabilities.IsWeapon(info.objectType.ToString());
        if (!mines && !weapon) return null;
        // 검수(2026-11-15) M6: the count is AIMaintenanceRules.SalvageLastToolSeen; here only what each carried slot holds.
        // slot -1: the item is not in the bag (it sits in the station: the resume and the request, review M2)
        var carried = AIInventory.CarriedSlots(world, player);
        return AIMaintenanceRules.SalvageLastToolSeen(mines, weapon, PlayerController.ItemIsBroken(item.objectData), carried.Count, k =>
        {
            int i = carried[k];
            if (i == slot || !AIInventory.Read(world, player, i, out var other) || other.objectID == ObjectID.None) return (false, false, false, false);
            var o = AIInventory.Info(other); if (o == null) return (false, false, false, false);
            return (true, PlayerController.ItemIsBroken(other.objectData), AIHandCapabilities.Mines(o.objectType.ToString(), other.objectID.ToString()), AIHandCapabilities.IsWeapon(o.objectType.ToString()));
        });
    }
#pragma warning disable CS0618 // The approved runtime entry is the game's public PugQuerySystem singleton API.
    private static bool Bank(World world, out PugDatabase.DatabaseBankCD bank)
    {
        bank = default;
        var q = world.GetExistingSystemManaged<PugQuerySystem>();
        return q != null && q.TryGetSingleton<PugDatabase.DatabaseBankCD>(out bank);
    }
#pragma warning restore CS0618
    private static string SalvageKind(World world, ContainedObjectsBuffer item)
    {
        try
        {
            var info = AIInventory.Info(item); var baseInfo = PugDatabase.GetObjectInfo(item.objectID) ?? info;
            if (info == null || !Bank(world, out var bank)) return "분해 대상의 게임 물품 정보 미확인";
            var em = world.EntityManager;
            // the server judges the prefab without the variation (TrySalvageObject :1273)
            Entity primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob);
            if (primary == Entity.Null || !em.Exists(primary)) return "분해 대상의 게임 prefab 미확인";
            bool levelled = em.HasBuffer<LevelEntitiesBuffer>(primary);
            bool tagged = em.HasComponent<ObjectCategoryTagsCD>(primary) && ObjectCategoryTagsCD.HasTag(em.GetComponentData<ObjectCategoryTagsCD>(primary).tagsBitMask, ObjectCategoryTag.CanBeSalvaged);
            return AIMaintenanceRules.SalvageKind(info.isStackable || baseInfo.isStackable, levelled, tagged, info.rarity == Rarity.Legendary || baseInfo.rarity == Rarity.Legendary);
        }
        catch (Exception e) { return "분해 대상 규칙 미확인: " + e.GetType().Name; }
    }
    // What the game's formulas give for this exact item (GetScrapPartsValue :1249-1263 with the item's variation prefab;
    // the materials from the base ObjectInfo and the base prefab's max durability, TrySalvageObject :1281-1300).
    private static bool SalvageExpect(World world, ContainedObjectsBuffer item, MaintenanceRequest request, out string why)
    {
        why = "분해 예상 결과 미확인"; request.Parts.Clear();
        try
        {
            if (!Bank(world, out var bank)) return false;
            var em = world.EntityManager;
            Entity varied = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob, item.variation), primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob);
            bool both = varied != Entity.Null && em.Exists(varied) && em.HasComponent<DurabilityCD>(varied) && em.HasComponent<LevelCD>(varied);
            request.ExpectedScrap = AIMaintenanceRules.SalvageScrap(both, both ? em.GetComponentData<LevelCD>(varied).level : 0, both ? em.GetComponentData<DurabilityCD>(varied).repairCostMultiplier : 0f);
            int max = primary != Entity.Null && em.Exists(primary) && em.HasComponent<DurabilityCD>(primary) ? em.GetComponentData<DurabilityCD>(primary).maxDurability : 0;
            var info = PugDatabase.GetObjectInfo(item.objectID) ?? AIInventory.Info(item);
            if (info?.requiredObjectsToCraft != null)
                foreach (var part in info.requiredObjectsToCraft)
                {
                    if (part == null || part.objectID == ObjectID.None) continue;
                    AIMaintenanceRules.SalvageMaterial(part.amount, item.amount, max, info.salvageMultiplier, out int lo, out int hi);
                    if (hi > 0) request.Parts.Add((part.objectID, lo, hi));
                }
            why = null; return true;
        }
        catch (Exception e) { why = "분해 예상 결과 미확인: " + e.GetType().Name; return false; }
    }
    private static string ExpectText(MaintenanceRequest request)
    {
        string parts = request.Parts.Count == 0 ? "" : ", 재료 일부 " + string.Join(", ", request.Parts.ConvertAll(x => $"{x.item} {(x.min == x.max ? x.min.ToString() : x.min + "~" + x.max)}"));
        return $"ScrapPart {request.ExpectedScrap}{parts}(게임 식으로 계산한 예상)";
    }
    // 검수 고칠 것 1: do the results fit the main bag? Seen before the put and again before the salvage request
    // (AIMaintenanceRules.SalvageRoom). itemInBag: the item still sits in its bag slot, which the put will empty.
    // A stack "has room" when the most that can come still fits under the game's 9999 (CreateObject :411-412).
    // 검수(2026-11-15) M5: the count is AIMaintenanceRules.SalvageRoomSeen; here only what each main slot holds (a slot that
    // cannot be read counts as nothing: neither empty nor a stack).
    private static string SalvageRoomWhy(World world, Entity player, MaintenanceRequest request, bool itemInBag)
    {
        int start = AIInventory.MainStart(world, player), end = AIInventory.MainEnd(world, player);
        var parts = request.Parts;
        return AIMaintenanceRules.SalvageRoomSeen(Math.Max(0, end - start), k =>
        {
            if (!AIInventory.Read(world, player, start + k, out var x)) return (-1, 0, false);
            return x.objectID == ObjectID.None ? (0, 0, false) : ((int)x.objectID, x.amount, AIInventory.Info(x)?.isStackable == true);
        }, itemInBag && AIInventory.IsMain(world, player, request.SourceSlot), (int)ObjectID.ScrapPart, request.ExpectedScrap, parts.Count, j => ((int)parts[j].item, parts[j].max));
    }
    // The station's own slots (inventory 0, the range the game's button sends) and the RandomCD the server needs.
    private static bool SalvageInventory(World world, Entity station, out int start, out int size, out string why)
    {
        start = 0; size = 0; var em = world.EntityManager;
        if (!em.Exists(station) || !em.HasBuffer<InventoryBuffer>(station) || !em.HasBuffer<ContainedObjectsBuffer>(station)) { why = "분해대의 보관 칸(InventoryBuffer)을 읽을 수 없음"; return false; }
        var inventories = em.GetBuffer<InventoryBuffer>(station, true);
        if (inventories.Length == 0 || inventories[0].size <= 0) { why = "분해대 보관 칸 설정 없음"; return false; }
        start = inventories[0].startIndex; size = inventories[0].size;
        if (start < 0 || start + size > em.GetBuffer<ContainedObjectsBuffer>(station, true).Length) { why = "분해대 보관 칸 범위가 실제 칸 수와 다름"; return false; }
        if (inventories[0].cantAddObjectsToInventory) { why = "분해대 보관 칸 넣기 제한"; return false; }
        if (!em.HasComponent<RandomCD>(station)) { why = "분해대에 RandomCD 없음(게임이 물건만 없애고 결과를 주지 않는 경우라 요청하지 않음)"; return false; }
        why = null; return true;
    }
    // 검수(2026-11-15) M2·L3: whether the current goal salvages the item already put into the station, by one rule
    // (AIMaintenanceRules.SalvageResumeWhy) for the choice, the life list, the revalidation and the take-back offer; the
    // last usable pick / weapon is looked at again now (the bag without the put item).
    private static string ResumeWhy(World world, Entity player, State s, Pending p, AIGoal g)
    {
        if (g == null || p == null) return "분해 목표 또는 분해대 투입 기록 없음";
        // a goal with a pin means that very piece; one with none means the put item by its item and the slot it was put from
        bool active = ActiveSalvageTarget(s, g, out string activeItem, out int activeSlot, out bool pinKnown, out var stamp, out SlotPin pin);
        bool namesPut = active && (pin != null ? pin.Same(p.Request.Pin)
            : activeSlot == p.Request.SourceSlot && string.Equals(activeItem, p.Request.BeforeItem.objectID.ToString(), StringComparison.Ordinal));
        bool pinned = active && pinKnown;
        return AIMaintenanceRules.SalvageResumeWhy(new AIMaintenanceRules.SalvageResumeFacts
        {
            Closed = EndedFor(s, g) != null,
            PutSeenIdle = p.PutConfirmed && p.PostedKind == "put",
            NamesPutItemAndSlot = namesPut,
            PinKnown = pinned, PinIsThePutItem = pinned && stamp.Exact(AIInventory.Stamp(p.Request.BeforeItem)),
            LastTool = LastTool(world, player, -1, p.Current),
        });
    }
    private static bool ResumesIt(World world, Entity player, State s, Pending p, AIGoal g)
        => g != null && p != null && AIMaintenanceRules.WhereMatches(g.where, p.Request.Where) && ResumeWhy(world, player, s, p, g) == null;
    private static AICandidate SalvageCandidate(World world, Entity player, AIObservation observation, LifeSelection selection, State s)
    {
        var g = SalvageGoal();
        if (g == null) { s.LastResult = "분해는 되돌릴 수 없어 현재 목표가 item·slot을 둘 다 정한 물건만 실행"; return null; }
        // one salvage request per goal: after it was posted this goal never puts or posts again
        var ended = EndedFor(s, g);
        if (ended != null) { s.LastResult = ended.Fact + " 이 목표로는 다시 넣거나 분해하지 않음"; return null; }
        if (s.Repair != null) { s.LastResult = PendingText(s.Repair) + $"; 게시한 {AIMaintenanceRules.ModeWord(s.Repair.Request.Mode)} 요청 처리 확인 전 분해 없음"; return null; }
        if (s.Pending != null && s.Pending.Posted && QueueReady(world, player, s.Pending, false) != null) { s.LastResult = PendingText(s.Pending) + "; 자기 업그레이드/회수 요청 처리 확인 뒤 분해 가능"; return null; }
        var p = s.Salvage;
        if (p != null && (!p.PutConfirmed || p.PostedKind != "put")) { s.LastResult = SalvageText(p) + "; 게시한 분해대 요청의 처리·결과 확인 대기"; return null; }
        bool resume = p != null;
        if (selection.Slot < 0) { s.LastResult = "분해할 가방 칸이 정해지지 않음"; return null; }
        bool named = ActiveSalvageTarget(s, g, out string activeItem, out int activeSlot, out _, out _, out SlotPin activePin);
        ContainedObjectsBuffer item; string where; int source;
        if (resume)
        {
            string resumeWhy = !AIMaintenanceRules.WhereMatches(selection.Where, p.Request.Where) ? AIMaintenanceRules.ResumeNotThisGoal : ResumeWhy(world, player, s, p, g);
            if (resumeWhy != null) { s.LastResult = SalvageText(p) + "; " + resumeWhy; return null; }
            item = p.Current; where = p.Request.Where; source = p.Request.SourceSlot;
        }
        else
        {
            where = AIMaintenanceRules.ResolveWhere(selection.Where, Facility("salvage").ToString(), KnownWheres(world, player, "salvage"), out string whereWhy);
            if (where == null) { s.LastResult = whereWhy; return null; }
            if (!named) { s.LastResult = "분해할 대상 슬롯이 정해지지 않음"; return null; }
            string target = SalvageSlot(world, player, activeSlot, activeItem, activeSlot, out item) ?? PinWhy(s, g, item);
            if (target != null) { s.LastResult = target; return null; }
            source = activeSlot;
        }
        var chosen = selection.Copy(); chosen.Item = item.objectID.ToString(); chosen.Where = where; chosen = AILife.Resolve(chosen);
        if (!chosen.MatchesGoal) { s.LastResult = "고른 분해 선택이 현재 목표의 item·slot·where와 다름; 분해하지 않음"; return null; }
        if (IsBatchSalvage(g) ? (s.SalvageGoal != null && s.SalvageGoal.IsCompleted) : AILife.RequestSatisfied(chosen)) { s.LastResult = "현재 분해 요청1의 실제 결과가 이미 확인됨"; return null; }
        if (observation == null) observation = AIObservation.Take(world, player, false);
        var hit = KnownStationsFor(world, player, "salvage").Find(x => AIMaintenanceRules.WhereMatches(chosen.Where, x.where));
        if (hit.where == null) { s.LastResult = "선택 시설의 현재 모습 또는 기존 기억 없음"; return null; }
        if (chosen.Where != hit.where) { chosen.Where = hit.where; chosen = AILife.Resolve(chosen); }
        if (!hit.inView)
        {
            if (AIVision.CanSee(observation.pos, hit.tile)) { s.LastResult = "선택 시설의 현재 모습 또는 기존 기억 없음"; return null; }
            var memory = new AIMemory.Station { id = hit.id, tile = hit.tile, seenUnix = hit.seenUnix };
            var route = AIApproach.FirstCached(world, player, AICraft.StandTilesFor(world, player, memory), out int2 stand, out string routeWhy);
            if (route == null) { s.LastResult = $"{chosen.Where}로 가는 길 없음({routeWhy})"; return null; }
            var move = AIApproach.WalkCandidate(stand, "기억한 정비 시설", false, WalkTargetKind.Maintenance); move.life = chosen; return move;
        }
        Entity atEntity = hit.visibleEntity;
        if (!Station(world, player, atEntity, ObjectID.SalvageAndRepairStation, out var tile, out _, out string why)) { s.LastResult = why; return null; }
        if (!SalvageInventory(world, atEntity, out int start, out int size, out why)) { s.LastResult = why; return null; }
        int input; ContainedObjectsBuffer beforeInput = default;
        if (resume)
        {
            input = p.Request.InputSlot;
            if (p.Request.Station != atEntity || !AIInventory.Read(world, atEntity, input, out var inside) || !inside.EqualsExact(p.Current)) { s.LastResult = SalvageText(p) + "; 분해대 그 칸의 물건을 넣은 그대로 확인하지 못함"; return null; }
        }
        else
        {
            Entity stationEntity = atEntity;
            input = AIMaintenanceRules.SalvageInputSlot(start, size, i => AIInventory.Read(world, stationEntity, i, out var x) && x.objectID == ObjectID.None);
            if (input < 0) { s.LastResult = $"{chosen.Where} 분해대 보관 칸 {size}개가 모두 차 있음; 넣을 빈칸 없음"; return null; }
            if (!AIInventory.Read(world, atEntity, input, out beforeInput)) { s.LastResult = "분해대 빈칸을 읽을 수 없음"; return null; }
            if (!AIInventory.CanRemove(world, player, source)) { s.LastResult = "분해 대상 출발 슬롯 꺼내기 제한"; return null; }
            why = AIInventory.SlotAllows(world, atEntity, input, item); if (why != null) { s.LastResult = "분해대 칸: " + why; return null; }
        }
        var request = new MaintenanceRequest { Mode = "salvage", Selection = chosen.Copy(), World = world, Owner = AIAgent.Cur.Id, Player = player, SourceSlot = source, Pin = activePin, SourceGear = false, BeforeItem = resume ? p.Request.BeforeItem : item, BeforeInput = beforeInput, Station = atEntity, Tile = tile, Where = chosen.Where, InputSlot = input, Resume = resume, PendingRun = resume ? p.Run : 0 };
        if (!SalvageExpect(world, item, request, out why)) { s.LastResult = why; return null; }
        // the results must fit the bag before anything is posted (they are dropped at the feet otherwise)
        why = SalvageRoomWhy(world, player, request, !resume); if (why != null) { s.LastResult = $"{chosen.Where} {AIInventory.Text(item)}: {why}"; return null; }
        request.Key = $"maintain:salvage:{player.Index}.{player.Version}:s{source}:{Identity(item)}:{atEntity.Index}.{atEntity.Version}:i{input}:{(resume ? "resume" + p.Run : "new")}:one";
        request.NormalizedKey = $"maintain:salvage:#:s#:{IdentityShape(item)}:#:i#:{(resume ? "resume#" : "new")}:one";
        chosen.OfferedCount = 1;
        return new AICandidate { kind = "maintain", key = request.Key, entity = atEntity, tile = tile, itemId = item.objectID, itemVariation = item.variation, itemCount = 1, life = chosen, maintenance = request, progress = chosen.MatchesGoal };
    }
    // The goal still means this piece (with no pin: this item and slot), and it is the goal this request was chosen for.
    private static bool GoalNames(MaintenanceRequest request)
    {
        var g = SalvageGoal();
        if (g == null || !ReferenceEquals(request.Selection?.Goal, g)) return false;
        return ActiveSalvageTarget(Sync(request.World, request.Player), g, out string item, out int slot, out _, out _, out SlotPin pin)
            && (pin != null ? pin.Same(request.Pin) : request.Pin == null && slot == request.SourceSlot)
            && string.Equals(item, request.BeforeItem.objectID.ToString(), StringComparison.Ordinal);
    }
    // The checks of a new (not yet put) salvage: the goal still means this piece, it is still in the request's slot, exactly the
    // item fixed when the goal was set, the results fit the bag, the chosen station slot is still empty and takes it.
    private static string SalvagePutReady(World world, Entity player, MaintenanceRequest request, State s)
    {
        LastFailShape = null;
        if (!GoalNames(request)) return "분해 목표(item·slot)가 바뀜; 분해하지 않음";
        var g = SalvageGoal();
        if (!ActiveSalvageTarget(s, g, out string activeItem, out int activeSlot, out _, out _, out _)) return "분해 목표(item·slot)가 바뀜; 분해하지 않음";
        string target = SalvageSlot(world, player, request.SourceSlot, activeItem, activeSlot, out var item) ?? PinWhy(s, g, item); if (target != null) return target;
        if (!item.EqualsExact(request.BeforeItem)) return "선택 뒤 분해 대상의 variation/aux/상태가 바뀜";
        AIMaintenanceRules.LastRoomShape = null;
        string room = SalvageRoomWhy(world, player, request, true); if (room != null) return room;
        if (!AIInventory.Read(world, request.Station, request.InputSlot, out var input) || !input.EqualsExact(request.BeforeInput) || input.objectID != ObjectID.None) return "고른 분해대 빈칸이 더는 비어 있지 않음";
        if (!AIInventory.CanRemove(world, player, request.SourceSlot)) return "분해 대상 출발 슬롯 꺼내기 제한";
        return AIInventory.SlotAllows(world, request.Station, request.InputSlot, item);
    }
    private static string SalvageStale(World world, Entity player, MaintenanceRequest request, State s)
    {
        LastFailShape = null;
        AIMaintenanceRules.LastRoomShape = null;
        if (!GoalNames(request)) return "분해 목표(item·slot)가 바뀜; 분해하지 않음";
        var endedCheck = EndedFor(s, SalvageGoal());
        if (endedCheck != null) LastFailShape = (string.IsNullOrEmpty(endedCheck.FactShape) ? endedCheck.Fact : endedCheck.FactShape) + " 이 목표로는 다시 넣거나 분해하지 않음";
        var ended = EndedFor(s, SalvageGoal()); if (ended != null) return ended.Fact + " 이 목표로는 다시 넣거나 분해하지 않음";
        if (s.Repair != null) return $"기존 자기 {AIMaintenanceRules.ModeWord(s.Repair.Request.Mode)} 요청의 처리가 남아 있음";
        if (s.Pending != null && s.Pending.Posted && QueueReady(world, player, s.Pending, false) != null) return "기존 자기 업그레이드/회수 요청의 처리가 남아 있음";
        if (!Station(world, player, request.Station, ObjectID.SalvageAndRepairStation, out var t, out _, out string reason) || math.any(t != request.Tile)) return reason ?? "선택 분해대 위치 변경";
        if (!SalvageInventory(world, request.Station, out _, out _, out reason)) return reason;
        string gate = AIInventory.Gate(world, player); if (gate != null) return gate;
        var p = s.Salvage;
        if (request.Resume)
        {
            if (p == null || p.Run != request.PendingRun || !p.PutConfirmed || p.PostedKind != "put") return "이어서 분해할 자기 투입 기록이 바뀜";
            if (QueueReady(world, player, p, false) != null) return "직전 자기 분해 요청 처리 미확인";
            if (!AIInventory.Read(world, request.Station, request.InputSlot, out var inside) || !inside.EqualsExact(p.Current)) return "분해대에 넣어 둔 물건이 그 칸에서 바뀜; 분해하지 않음";
            return ResumeWhy(world, player, s, p, SalvageGoal()) ?? SalvageRoomWhy(world, player, request, false);
        }
        if (p != null) return "기존 자기 분해 요청/투입물의 처리가 남아 있음";
        return SalvagePutReady(world, player, request, s);
    }
    internal static PendingHandle BeginSalvage(World world, Entity player, MaintenanceRequest request)
    {
        var s = Sync(world, player);
        if (EndedFor(s, request.Selection?.Goal as AIGoal) != null) return null;
        if (request.Resume) return s.Salvage != null && s.Salvage.Run == request.PendingRun && s.Salvage.PutConfirmed && s.Salvage.PostedKind == "put" ? new PendingHandle(s.Salvage) : null;
        if (s.Salvage != null || s.Repair != null || s.Pending != null && s.Pending.Posted && QueueReady(world, player, s.Pending, false) != null) return null;
        var p = new Pending { Run = ++s.NextRun, Request = request, Current = request.BeforeItem };
        request.PendingRun = p.Run; s.Salvage = p;
        return new PendingHandle(p);
    }
    internal static string SalvageLive(World world, Entity player, MaintenanceRequest request)
    {
        if (!ReferenceEquals(request.World, world) || request.Player != player || request.Owner != AIAgent.Cur.Id) return "분해 실행 중 월드/캐릭터/플레이어 신원 변경";
        if (!Station(world, player, request.Station, ObjectID.SalvageAndRepairStation, out var tile, out _, out string why) || math.any(tile != request.Tile)) return why ?? "분해대 위치 변경";
        return math.distance(AIBody.Pos(world, player).xz, (float2)tile) > AICraft.StationRange ? "분해 중 시설 거리 이탈" : null;
    }
    // What this run does next (AIMaintenanceRules.SalvageNext) from what is seen now; why = the words of a wait or a refusal.
    internal static string SalvageStep(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out string why)
    {
        var p = handle.Value; var s = Sync(world, player); why = null; LastFailShape = null;
        ObserveSalvagePut(world, player, p);
        string waiting = p.Posted ? QueueReady(world, player, p, false) : null;
        var f = new AIMaintenanceRules.SalvageFacts
        {
            Closed = EndedFor(s, request.Selection?.Goal as AIGoal) != null,
            GoalNames = GoalNames(request),
            PutPosted = p.Posted || p.PutConfirmed,
            PutProcessed = p.PostedKind != "put" || waiting == null,
            PutSeen = p.PutConfirmed,
            ExactInStation = AIInventory.Read(world, request.Station, request.InputSlot, out var inside) && inside.EqualsExact(p.Current),
            SalvagePosted = p.PostedKind == "salvage",
            SalvageProcessed = p.PostedKind == "salvage" && waiting == null,
        };
        string room = f.SalvagePosted ? null : SalvageRoomWhy(world, player, request, !f.PutPosted);
        string roomShape = room != null ? (AIMaintenanceRules.LastRoomShape ?? room) : null;
        f.Room = room == null;
        if (f.SalvagePosted && f.SalvageProcessed) SalvageSeen(world, player, p, out f.ItemGone, out f.ScrapUp);
        string step = AIMaintenanceRules.SalvageNext(f);
        switch (step)
        {
            case AIMaintenanceRules.StepWaitPut: case AIMaintenanceRules.StepWaitSalvage: why = waiting ?? "요청 처리 미확인"; LastFailShape = why; break;
            case AIMaintenanceRules.StepRefuseClosed:
            {
                var ended = EndedFor(s, request.Selection?.Goal as AIGoal);
                why = ended?.Fact + " 이 목표로는 다시 넣거나 분해하지 않음";
                LastFailShape = (string.IsNullOrEmpty(ended?.FactShape) ? ended?.Fact : ended.FactShape) + " 이 목표로는 다시 넣거나 분해하지 않음";
                break;
            }
            case AIMaintenanceRules.StepRefuseGoal: why = f.PutSeen ? "분해 목표(item·slot)가 바뀜; 분해하지 않음(물건은 분해대 칸에 남음; 분해대 가까이에서 프로그램이 자동으로 가방에 되찾음)" : "분해 목표(item·slot)가 바뀜; 분해하지 않음"; LastFailShape = why; break;
            case AIMaintenanceRules.StepRefuseRoom:
            {
                string tail = f.PutSeen ? "(물건은 분해대 칸에 남음; 다른 목표로 가방을 비우는 동안 프로그램이 물건을 가방 빈칸으로 되찾음 — 비운 뒤 같은 item·slot으로 다시 분해)" : "";
                why = room + tail;
                LastFailShape = (roomShape ?? room) + tail;
                break;
            }
            case AIMaintenanceRules.StepRefuseChanged: why = "분해대 칸의 물건이 넣은 것과 다름; 분해하지 않음"; LastFailShape = why; break;
        }
        return step;
    }
    // Step 1: the normal MoveAmount of the exact item from the bag slot into the chosen empty station slot (what dragging
    // it into the station's window sends). Posted once; ObserveSalvagePut tells when both sides show it.
    internal static bool SalvagePut(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out string why)
    {
        var p = handle.Value; var s = Sync(world, player); LastFailShape = null;
        if (!ReferenceEquals(s.Salvage, p)) { why = "자기 분해 기록이 바뀜; 넣지 않음"; return false; }
        if (p.Posted) { why = "이미 게시한 분해 요청이 있음; 다시 넣지 않음"; return false; }
        if (EndedFor(s, request.Selection?.Goal as AIGoal) != null) { why = "이 목표의 분해 요청은 이미 나갔음; 다시 넣지 않음"; return false; }
        why = SalvagePutReady(world, player, request, s); if (why != null) { if (LastFailShape == null) LastFailShape = AIMaintenanceRules.LastRoomShape; return false; }
        if (!SalvageInventory(world, request.Station, out int start, out int size, out why)) { LastFailShape = why; return false; }
        why = AIInventory.Gate(world, player); if (why != null) { LastFailShape = why; return false; }
        var move = new AIInventoryMove { mode = "salvage_put", key = request.Key + ":put", normalizedKey = (request.NormalizedKey ?? request.Key) + ":put", label = "정확 물건 분해대 빈칸 투입1", fromEntity = player, toEntity = request.Station, from = request.SourceSlot, to = request.InputSlot, count = 1, beforeFrom = request.BeforeItem, beforeTo = request.BeforeInput, chest = request.Station, goal = null, maintenance = request };
        why = Barrier(world, player, s.Pending, move); if (why != null) { LastFailShape = why; return false; }
        AIPlanner.UnusedMatch(world, player);   // the piece's record is the one of this slot
        p.Mark = AIPlanner.UnusedMark(request.BeforeItem.objectID, request.BeforeItem.variation, request.SourceSlot);
        var change = Create.MoveAmount(player, request.SourceSlot, request.Station, request.InputSlot, start + size, 1, false);
        if (!AICraft.QueueInventoryChange(world, player, change, out var tick, out why)) { LastFailShape = why; return false; }
        p.PutMove = move;
        p.RecordPost(tick, change, "put");
        SetSlotObservation(p, "분해대 투입 요청 게시; 처리/양쪽 이동 미확인");
        return true;
    }
    // The put as seen: the request was processed and the chosen station slot holds exactly the item — the bag slot lost it (both
    // sides counted) or, 실기 결함 후보 1 (2026-11-26, PL:2478), the bag slot no longer holds it because something else filled it right
    // after the put (AIMaintenanceRules.SalvagePutSeen). Then the record stays "put" (the item is in the station): the same goal
    // salvages it on, any other goal has it taken back by the code (AutoTake), and the report says so.
    private static void ObserveSalvagePut(World world, Entity player, Pending p)
    {
        if (p.PutConfirmed || !p.Posted || p.PostedKind != "put" || p.PutMove == null || QueueReady(world, player, p, false) != null) return;
        bool both = p.PutMove.ObservedAmount(world, pendingMaintenance: true) == 1;
        bool inStation = AIInventory.Read(world, p.Request.Station, p.Request.InputSlot, out var put) && p.PutMove.MatchesEquipmentReceipt(put);
        bool stillInBag = AIInventory.Read(world, player, p.Request.SourceSlot, out var from) && from.EqualsExact(p.Request.BeforeItem);
        if (AIMaintenanceRules.SalvagePutSeen(both, inStation, stillInBag))
            p.ConfirmSalvagePut(put, both ? null : $"투입 확인: 분해대 칸 {p.Request.InputSlot}에 넣은 물건 그대로 있음(가방 칸 {p.Request.SourceSlot}은 그새 {AIInventory.Text(from)}(으)로 바뀜)");
    }
    // The put request was processed and the move is not seen: the record ends with what is seen (no retry, no salvage).
    internal static string SalvagePutFailed(World world, Entity player, PendingHandle handle, int runId = 0) => SalvagePutFailed(world, player, Sync(world, player), handle.Value, runId);
    private static string SalvagePutFailed(World world, Entity player, State s, Pending p, int runId = 0)
    {
        bool untouched = AIInventory.Read(world, player, p.Request.SourceSlot, out var from) && from.EqualsExact(p.Request.BeforeItem);
        string fact = untouched ? "분해대 투입 요청은 처리됐지만 물건이 가방 칸에 그대로 있음(이동 없음); 분해하지 않음"
            : $"분해대 투입 요청은 처리됐지만 고른 분해대 칸 {p.Request.InputSlot}에서 물건을 확인하지 못함(가방 칸 {p.Request.SourceSlot}은 바뀜; {p.Request.Where}의 보관 칸을 직접 확인); 분해 요청 없음";
        LastFailShape = untouched ? fact
            : $"분해대 투입 요청은 처리됐지만 고른 분해대 칸 #에서 물건을 확인하지 못함(가방 칸 #은 바뀜; {AIFailureText.WhereShape(p.Request.Where)}의 보관 칸을 직접 확인); 분해 요청 없음";
        if (ReferenceEquals(s.Salvage, p)) s.Salvage = null;
        SettledResult(s, p, MaintenanceResultFact.TextOutcome(fact), false, runId);
        return fact;
    }
    // Step 2: the game's salvage inventory change on the one station slot that holds the confirmed item. Never repeated:
    // from here on the goal it was posted for is closed for any further put or request (SalvageEnd).
    internal static bool PostSalvage(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out string why)
    {
        var p = handle.Value; var s = Sync(world, player);
        if (!ReferenceEquals(s.Salvage, p)) { why = "자기 분해 기록이 바뀜; 분해 요청 없음"; return false; }
        if (p.PostedKind != "put") { why = "이미 게시한 분해대 요청이 있음; 다시 요청하지 않음"; return false; }
        var g = SalvageGoal();
        // 검수(2026-11-15): whether the request goes out is AIMaintenanceRules.SalvagePostWhy; M2: the last usable pick /
        // weapon is looked at again here (the item sits in the station, so the bag is counted without it), resume or not
        bool names = GoalNames(request);
        string activeItem = ActiveSalvageTarget(s, g, out string ai, out _, out _, out _, out _) ? ai : "";
        bool exact = g != null && AIInventory.Read(world, request.Station, request.InputSlot, out var inside) && inside.EqualsExact(p.Current)
            && !string.IsNullOrEmpty(activeItem) && string.Equals(inside.objectID.ToString(), activeItem, StringComparison.Ordinal);
        why = AIMaintenanceRules.SalvagePostWhy(new AIMaintenanceRules.SalvagePostFacts
        {
            GoalNames = names, Closed = EndedFor(s, g) != null,
            Station = SalvageLive(world, player, request) ?? (SalvageInventory(world, request.Station, out _, out _, out string inventoryWhy) ? null : inventoryWhy) ?? AIInventory.Gate(world, player),
            PutSeen = p.PutConfirmed, PrevProcessed = QueueReady(world, player, p, false) == null, ExactInStation = exact,
            Kind = exact ? SalvageKind(world, p.Current) : null,
            Room = SalvageRoomWhy(world, player, request, false),
            LastTool = exact ? LastTool(world, player, -1, p.Current) : null,
        });
        if (why != null) return false;
        p.MaterialsBefore.Clear(); var held = Main(world, player);
        held.TryGetValue(ObjectID.ScrapPart, out int scrap); p.MaterialsBefore[ObjectID.ScrapPart] = scrap;
        foreach (var part in request.Parts) { held.TryGetValue(part.item, out int n); p.MaterialsBefore[part.item] = n; }
        var data = Create.SalvageAll(request.Station, player, AIBody.Pos(world, player), request.InputSlot, 1);
        if (!AICraft.QueueInventoryChange(world, player, data, out var tick, out why)) return false;
        p.Request.ExpectedScrap = request.ExpectedScrap;
        if (!ReferenceEquals(p.Request, request)) { p.Request.Parts.Clear(); p.Request.Parts.AddRange(request.Parts); }
        p.RecordPost(tick, data, "salvage");
        SetSlotObservation(p, "분해 요청 게시; 소비/물건·가방 변화 미확인");
        s.SalvageEnded = new SalvageEnd { Goal = g, Stage = 0, Slot = p.Request.SourceSlot, Where = request.Where, Fact = $"이 목표의 분해 요청은 이미 게시됨({AIInventory.Text(p.Current)}, {request.Where} 칸 {request.InputSlot}); 처리·결과 확인 대기.", FactShape = $"이 목표의 분해 요청은 이미 게시됨({p.Current.objectID}(변형 #, 개수 #), {AIFailureText.WhereShape(request.Where)} 칸 #); 처리·결과 확인 대기." };
        return true;
    }
    // What is seen after the salvage request: the item left the station slot / the bag's ScrapPart went up.
    private static void SalvageSeen(World world, Entity player, Pending p, out bool gone, out bool scrapUp)
    {
        gone = AIInventory.Read(world, p.Request.Station, p.Request.InputSlot, out var inside) && !SameObject(inside, p.Current);
        var now = Main(world, player); now.TryGetValue(ObjectID.ScrapPart, out int after); p.MaterialsBefore.TryGetValue(ObjectID.ScrapPart, out int before);
        scrapUp = after > before;
    }
    private static bool ConfirmSalvage(World world, Entity player, Pending p, out MaintenanceResultFact outcome, out bool read, out bool gone, out bool exact)
    {
        var request = p.Request;
        read = AIInventory.Read(world, request.Station, request.InputSlot, out var inside);
        gone = read && !SameObject(inside, p.Current);
        exact = read && inside.EqualsExact(p.Current);
        var now = Main(world, player); now.TryGetValue(ObjectID.ScrapPart, out int after); p.MaterialsBefore.TryGetValue(ObjectID.ScrapPart, out int before);
        int confirmed = AIMaintenanceRules.SalvageConfirmed(gone, before, after);
        var parts = new List<MaintenanceSalvagePartDelta>();
        foreach (var part in request.Parts)
        {
            if (part.item == ObjectID.ScrapPart) continue;
            p.MaterialsBefore.TryGetValue(part.item, out int b); now.TryGetValue(part.item, out int a);
            parts.Add(new MaintenanceSalvagePartDelta(part.item.ToString(), b, a, part.min, part.max));
        }
        string noScrap = "";
        if (gone && after <= before)
        {
            bool roomNow = SalvageRoomWhy(world, player, new MaintenanceRequest { ExpectedScrap = request.ExpectedScrap, SourceSlot = -1 }, false) == null;
            noScrap = AIMaintenanceRules.SalvageNoScrapWhy(roomNow, inside.objectID == ObjectID.None, AIInventory.Text(inside));
        }
        bool done = confirmed == 1;
        string settle = AIMaintenanceRules.SalvageSettle(done, read, gone, exact);
        bool keep = settle == AIMaintenanceRules.SettleKeepPut;
        outcome = MaintenanceResultFact.SalvageOutcome(
            done, keep, request.InputSlot, read, gone, exact,
            ItemFactOf(p.Current), before, after, request.ExpectedScrap,
            parts.ToArray(), noScrap);
        return done;
    }
    // The processed salvage request is settled once, by the running skill or by the observer: the record ends, and the
    // goal it was posted for is marked done (seen change) or unconfirmed (closed as it is by AIGoals.CheckDone) — in
    // both cases that goal never puts or posts again.
    internal static bool SettleSalvage(World world, Entity player, PendingHandle handle, out string fact, int runId = 0) => SettleSalvage(world, player, Sync(world, player), handle.Value, out fact, runId);
    private static bool SettleSalvage(World world, Entity player, State s, Pending p, out string fact, int runId = 0)
    {
        bool done = ConfirmSalvage(world, player, p, out var outcome, out bool read, out bool gone, out bool exact);
        string settle = AIMaintenanceRules.SalvageSettle(done, read, gone, exact);
        bool keep = settle == AIMaintenanceRules.SettleKeepPut;
        string result = AIMaintenanceFacts.RenderResult(outcome);
        bool forGoalNow = ReferenceEquals(s.SalvageEnded?.Goal, AIGoals.Goal);
        bool isBatchGoal = forGoalNow && s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision;
        bool batchContinue = false;
        if (s.SalvageEnded != null && s.SalvageEnded.Stage == 0)
        {
            if (done && isBatchGoal)
            {
                string doneItem = p.Request != null && p.Request.BeforeItem.objectID != ObjectID.None ? p.Request.BeforeItem.objectID.ToString() : "";
                int doneSlot = p.Request != null ? p.Request.SourceSlot : -1;
                s.SalvageGoal.RecordConfirmed(p.Run, p.PostedRev, doneSlot, doneItem, Math.Max(0, outcome.ScrapAfter - outcome.ScrapBefore));
                if (s.SalvageGoal.IsCompleted)
                {
                    s.SalvageEnded.Stage = 1;
                    s.SalvageEnded.Fact = result;
                }
                else
                {
                    batchContinue = true;
                }
            }
            else if (!done && isBatchGoal)
            {
                string partial = s.SalvageGoal.PartialDoneWords();
                s.SalvageEnded.Stage = 2;
                s.SalvageEnded.Fact = string.IsNullOrEmpty(partial) ? result : partial + "; " + result;
            }
            else
            {
                s.SalvageEnded.Stage = done ? 1 : 2;
                s.SalvageEnded.Fact = result;
            }
        }
        if (ReferenceEquals(s.Salvage, p))
        {
            if (keep) p.RetainSalvageInput();
            else s.Salvage = null;
        }
        if (done) AIPlanner.UnusedEnded(p.Mark);
        if (done && forGoalNow && p.Request != null && !string.IsNullOrEmpty(p.Request.Where))
        {
            string itemId = p.Request.BeforeItem.objectID != ObjectID.None ? p.Request.BeforeItem.objectID.ToString() : "";
            AIExperience.FacilityOk(AIGoals.Goal, "salvage", itemId, p.Request.Where);
        }
        SettledResult(s, p, outcome, ReferenceEquals(s.SalvageEnded?.Goal, AIGoals.Goal), runId); fact = result;
        if (batchContinue) s.SalvageEnded = null;
        return done;
    }

    // ---- 검수 고칠 것 4: an item put into the station and left there is taken back to the bag (not salvaged)
    private static bool ReturnOffered(World world, Entity player, State s)
    {
        var p = s.Salvage; if (p == null) return false;
        return AIMaintenanceRules.SalvageOfferReturn(p.PutConfirmed && p.PostedKind == "put", p.PostedKind == "salvage", p.Posted && QueueReady(world, player, p, false) != null, ResumesIt(world, player, s, p, SalvageGoal()));
    }
    // Offered under any goal (AIGoalFeatures) while the current goal is not this item's salvage: the action model takes the
    // item back; then another salvage goal is free to run.
    public static AICandidate ReturnCandidate(World world, Entity player, AIObservation observation)
    {
        if (!States.TryGetValue(AIAgent.Cur, out var known) || known.Salvage == null) return null;
        var s = Sync(world, player); ObservePending(world, player, s);
        var p = s.Salvage;
        if (p == null || !ReturnOffered(world, player, s)) return null;
        if (!Station(world, player, p.Request.Station, ObjectID.SalvageAndRepairStation, out var tile, out _, out _) || math.any(tile != p.Request.Tile)) return null;
        if (!AIInventory.Read(world, p.Request.Station, p.Request.InputSlot, out var inside) || !inside.EqualsExact(p.Current)) return null;
        if (AIInventory.Destination(world, player, p.Current, true, out int room) < 0 || room < 1) return null;
        var request = new MaintenanceRequest { Mode = "salvage_return", World = world, Owner = AIAgent.Cur.Id, Player = player, PendingRun = p.Run, SourceSlot = p.Request.SourceSlot, BeforeItem = p.Current, Station = p.Request.Station, Tile = tile, Where = p.Request.Where, InputSlot = p.Request.InputSlot };
        request.Key = $"maintain:salvage_return:{player.Index}.{player.Version}:p{p.Run}";
        request.NormalizedKey = "maintain:salvage_return:#:p#";
        return new AICandidate { kind = "maintain", key = request.Key, entity = request.Station, tile = tile, itemId = p.Current.objectID, itemVariation = p.Current.variation, itemCount = 1, maintenance = request, progress = false };
    }
    // 분해대 되찾기 자동 (2026-11-25, 사용자 결정 "코드가 할 수 있는 간단한 일은 코드가 한다"; AIBrain.SalvTake.cs): the brain's
    // step-boundary look. The facts of the put record, the goal now (ResumesIt), the station and the bag are read here,
    // AIMaintenanceRules.AutoTake judges them, and the verdict's words go on the record (the report's salvage line). On "go"
    // the take is ReturnCandidate's — the same request, skill and guards as the decision model's '되찾기' choice.
    // on / busy / hostStopped: the brain's (the switch; a skill runs, a fight, a menu …; the host's /ai stop with no goal since);
    // danger: AIBaseTidyRun.Danger, read only when everything else says go (an observation; 재검수 하-R3: its own verdict and words).
    // null when nothing is started now.
    public static AICandidate AutoTake(World world, Entity player, float now, bool on, bool busy, bool hostStopped, Func<bool> danger, out string verdict, out long run)
    {
        verdict = AIMaintenanceRules.AutoTakeNone; run = 0;
        if (!States.TryGetValue(AIAgent.Cur, out var known) || known.Salvage == null) return null;   // one dictionary lookup without a record
        var s = Sync(world, player); ObservePending(world, player, s);
        var p = s.Salvage; if (p == null) return null;
        run = p.Run;
        bool seen = Station(world, player, p.Request.Station, ObjectID.SalvageAndRepairStation, out var tile, out _, out _) && !math.any(tile != p.Request.Tile);
        bool there = seen && AIInventory.Read(world, p.Request.Station, p.Request.InputSlot, out var inside) && inside.EqualsExact(p.Current);
        bool bagRoom = AIInventory.Destination(world, player, p.Current, true, out int room) >= 0 && room >= 1;
        int rev = AIGoals.GoalRevision;
        var f = new AIMaintenanceRules.AutoTakeFacts
        {
            On = on, Busy = busy, HostStopped = hostStopped,
            PutSeen = p.PutConfirmed && p.PostedKind == "put", SalvagePosted = p.PostedKind == "salvage", InFlight = p.Posted && QueueReady(world, player, p, false) != null,
            GoalResumes = ResumesIt(world, player, s, p, SalvageGoal()),   // the one rule of the choice, the revalidation and the model's take-back offer
            StationSeen = seen, ItemThere = there, BagRoom = bagRoom,
            Dist = math.distance(AIBody.Pos(world, player).xz, (float2)p.Request.Tile),
            Fails = AIMaintenanceRules.AutoTakeFailsNow(p.AutoFails, p.AutoFailRev, rev),   // 검수 하-4: a new goal counts again
            FailsAll = p.AutoFailsAll, SinceFail = p.AutoFailsAll > 0 ? now - p.AutoFailAt : 0f,   // 재검수 하-R2: the wait and the cap over every goal
            LetGos = AIMaintenanceRules.AutoTakeFailsNow(p.AutoLetGos, p.AutoLetGoRev, rev), SinceLetGo = p.AutoLetGos > 0 ? now - p.AutoLetGoAt : 0f,   // 재검수 하-R1
        };
        verdict = AIMaintenanceRules.AutoTake(f);
        if (verdict == AIMaintenanceRules.AutoTakeGo && danger != null && danger()) { f.Danger = true; verdict = AIMaintenanceRules.AutoTake(f); }
        p.AutoNote = AIMaintenanceRules.AutoTakeNote(verdict, f.Dist, seen, p.AutoLastFail);
        if (verdict != AIMaintenanceRules.AutoTakeGo) return null;
        var c = ReturnCandidate(world, player, null);
        if (c == null) { verdict = AIMaintenanceRules.AutoTakeNone; p.AutoNote = ""; }
        return c;
    }
    // The brain's take skill for that put failed (AIMaintenanceRules.AutoTakeEndCounts: a cancel — a goal change, /ai stop, a
    // reconnect, a fight — is no failure; the time limit is one): counted under the goal of now and over every goal, so the next
    // try waits (AutoTakeRetrySeconds from this failure, any goal) and the code stops after AutoTakeMaxFails for this goal or
    // AutoTakeMaxFailsAll for this put. A settled record (taken back, or gone from the slot) is no longer there: nothing to count.
    public static void AutoTakeFailed(World world, Entity player, long run, string why, float now)
    {
        if (!States.TryGetValue(AIAgent.Cur, out var s) || s.Salvage == null || s.Salvage.Run != run) return;
        var p = s.Salvage;
        p.AutoFails = AIMaintenanceRules.AutoTakeFailsNow(p.AutoFails, p.AutoFailRev, AIGoals.GoalRevision) + 1; p.AutoFailRev = AIGoals.GoalRevision; p.AutoFailsAll++; p.AutoFailAt = now; p.AutoLastFail = string.IsNullOrEmpty(why) ? "이유 없음" : why.Length > 60 ? why.Substring(0, 60) : why;
        p.AutoNote = AIMaintenanceRules.AutoTakeNote(p.AutoFailsAll >= AIMaintenanceRules.AutoTakeMaxFailsAll ? AIMaintenanceRules.AutoTakeGaveUpAll : p.AutoFails >= AIMaintenanceRules.AutoTakeMaxFails ? AIMaintenanceRules.AutoTakeGaveUp : AIMaintenanceRules.AutoTakeWait, 0f, true, p.AutoLastFail);
    }
    // 재검수 하-R1: the brain let the code's take go for danger / a fight (no failure): no start for AutoTakeLetGoWaitSeconds, and the
    // code stops for this goal after AutoTakeMaxLetGos (an enemy that never comes near the station's way cannot make it walk back and forth)
    public static void AutoTakeLetGo(long run, float now)
    {
        if (!States.TryGetValue(AIAgent.Cur, out var s) || s.Salvage == null || s.Salvage.Run != run) return;
        var p = s.Salvage;
        p.AutoLetGos = AIMaintenanceRules.AutoTakeFailsNow(p.AutoLetGos, p.AutoLetGoRev, AIGoals.GoalRevision) + 1; p.AutoLetGoRev = AIGoals.GoalRevision; p.AutoLetGoAt = now;
        p.AutoNote = AIMaintenanceRules.AutoTakeNote(p.AutoLetGos >= AIMaintenanceRules.AutoTakeMaxLetGos ? AIMaintenanceRules.AutoTakeLetGoOut : AIMaintenanceRules.AutoTakeLetGoWait, 0f, true, p.AutoLastFail);
    }
    private static string ReturnStale(World world, Entity player, MaintenanceRequest request, State s)
    {
        var p = s.Salvage;
        if (p == null || p.Run != request.PendingRun || !p.PutConfirmed || p.PostedKind == "salvage") return "되찾을 분해대 투입 기록이 바뀜(이미 정리됐거나 분해 요청이 나감)";
        if (p.PostedKind == "take") return null;   // posted by the running skill: it waits for the result
        if (ResumesIt(world, player, s, p, SalvageGoal())) return "현재 목표가 이 물건의 분해를 이어 감; 되찾지 않음";
        if (QueueReady(world, player, p, false) != null) return "직전 자기 분해대 요청 처리 미확인";
        if (!Station(world, player, request.Station, ObjectID.SalvageAndRepairStation, out var t, out _, out string reason) || math.any(t != request.Tile)) return reason ?? "분해대 위치 변경";
        string gate = AIInventory.Gate(world, player); if (gate != null) return gate;
        return AIInventory.Read(world, request.Station, request.InputSlot, out var inside) && inside.EqualsExact(p.Current) ? null : "분해대에 넣어 둔 물건이 그 칸에서 바뀜";
    }
    internal static bool ReturnTake(World world, Entity player, MaintenanceRequest request, out string why)
    {
        var s = Sync(world, player); var p = s.Salvage;
        why = ReturnStale(world, player, request, s); if (why != null) return false;
        if (p.PostedKind != "put") { why = "이미 되찾기 요청을 게시함"; return false; }
        if (math.distance(AIBody.Pos(world, player).xz, (float2)request.Tile) > AICraft.StationRange) { why = "되찾기 직전 시설 거리 이탈"; return false; }
        int slot = RecoveryDestination(world, player, request.SourceSlot, p.Current, out int room);
        if (slot < 0 || room < 1 || !AIInventory.Read(world, player, slot, out var before) || before.objectID != ObjectID.None) { why = "가방에 되찾을 빈칸 없음; 분해대 칸에 그대로 둠"; return false; }
        var move = new AIInventoryMove { mode = "salvage_take", key = request.Key + ":take", normalizedKey = (request.NormalizedKey ?? request.Key) + ":take", label = "분해대 칸에서 가방으로 되찾기1", fromEntity = request.Station, toEntity = player, from = request.InputSlot, to = slot, count = 1, beforeFrom = p.Current, beforeTo = before, chest = request.Station, goal = null, maintenance = request };
        why = Barrier(world, player, s.Pending, move); if (why != null) return false;
        var change = Create.MoveAmount(request.Station, request.InputSlot, player, slot, AIInventory.InventoryEnd(world, player, slot), 1, false);
        if (!AICraft.QueueInventoryChange(world, player, change, out var tick, out why)) return false;
        p.TakeMove = move;
        p.RecordPost(tick, change, "take");
        SetSlotObservation(p, "되찾기 요청 게시; 처리/양쪽 이동 미확인");
        return true;
    }
    // null while the take request is not processed yet (wait = the words); then the record is settled: got = received.
    internal static string ReturnSeen(World world, Entity player, MaintenanceRequest request, out bool settled, out bool got, int runId = 0)
    {
        var s = Sync(world, player); var p = s.Salvage; settled = false; got = false; LastFailShape = null;
        if (p == null || p.Run != request.PendingRun || p.PostedKind != "take") { settled = true; LastFailShape = s.LastResult; return s.LastResult; }
        string waiting = QueueReady(world, player, p, false); if (waiting != null) { LastFailShape = waiting; return waiting; }
        settled = true; return SettleReturn(world, player, s, p, out got, runId);
    }
    private static string SettleReturn(World world, Entity player, State s, Pending p, out bool got, int runId = 0)
    {
        got = p.TakeMove != null && p.TakeMove.ObservedAmount(world, pendingMaintenance: true) == 1 && AIInventory.Read(world, player, p.TakeMove.to, out var received) && p.TakeMove.MatchesEquipmentReceipt(received);
        if (got && AIInventory.Read(world, player, p.TakeMove.to, out var taken)) NoteGearMove(p.TakeMove.to, taken, GearSlotChangeKind.TakenFromStation);
        if (got) AIInventory.PinReturned(p.Request.Pin, p.TakeMove.to);
        string fact = got ? $"분해대 {p.Request.Where} 칸 {p.Request.InputSlot}에 넣어 둔 {AIInventory.Text(p.Current)}을(를) 가방 칸 {p.TakeMove.to}(으)로 되찾음(분해하지 않음; 양쪽 변화 확인)"
            : $"분해대 되찾기 요청은 처리됐지만 양쪽 이동을 확인하지 못함({p.Request.Where}의 보관 칸과 가방을 직접 확인); 이 분해 기록을 마침";
        LastFailShape = got ? fact
            : $"분해대 되찾기 요청은 처리됐지만 양쪽 이동을 확인하지 못함({AIFailureText.WhereShape(p.Request.Where)}의 보관 칸과 가방을 직접 확인); 이 분해 기록을 마침";
        if (ReferenceEquals(s.Salvage, p)) s.Salvage = null;
        SettledResult(s, p, MaintenanceResultFact.TextOutcome(fact), false, runId);
        return fact;
    }
    // Rebinds a SalvageAndRepairStation entity after chunk reload across Station, PutMove, and TakeMove.
    private static void RebindSalvage(World world, Pending p, Entity found = default(Entity))
    {
        var em = world.EntityManager;
        if (found == Entity.Null)
        {
            if (AtTile(em, p.Request.Station, ObjectID.SalvageAndRepairStation, p.Request.Tile)) return;
            found = FindAt(world, ObjectID.SalvageAndRepairStation, p.Request.Tile);
            if (found == Entity.Null) return;
        }
        p.Request.Station = found;
        if (p.PutMove != null) { p.PutMove.toEntity = found; p.PutMove.chest = found; }
        if (p.TakeMove != null) { p.TakeMove.fromEntity = found; p.TakeMove.chest = found; }
    }
    // Settles a parked salvage record when its station disappears from a continuously visible and loaded tile.
    internal static bool CheckSalvageStationGone(World world, Entity player, out string fact, out bool blocksCurrentGoal)
    {
        fact = ""; blocksCurrentGoal = false;
        if (!States.TryGetValue(AIAgent.Cur, out var known) || known.Salvage == null) return false;
        if (AIBody.Current is SalvageSkill ss && ss.Status == SkillStatus.Running
            || AIBody.Current is SalvageReturnSkill sr && sr.Status == SkillStatus.Running) return false;
        var s = Sync(world, player); ObservePending(world, player, s);
        var p = s.Salvage;
        if (p == null || !p.PutConfirmed || p.PostedKind != "put") return false;
        if (p.Posted && QueueReady(world, player, p, false) != null) return false;
        string holdKey = $"salvgone:{AIAgent.Cur?.Id}:{p.Run}@{p.Request.Tile.x},{p.Request.Tile.y}";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var em = world.EntityManager;
        if (AtTile(em, p.Request.Station, ObjectID.SalvageAndRepairStation, p.Request.Tile))
        {
            AIBaseStockReader.MoveHeld(holdKey, false, nowMs);
            return false;
        }
        bool canSee = AIVision.CanSee(AIBody.Pos(world, player), p.Request.Tile);
        bool sure = canSee && AIBaseStockReader.SureTiles(world)(p.Request.Tile.x, p.Request.Tile.y);
        bool held = AIBaseStockReader.MoveHeld(holdKey, canSee && sure, nowMs);
        if (!held) return false;
        Entity found = FindAt(world, ObjectID.SalvageAndRepairStation, p.Request.Tile, includeDisabled: true);
        if (found != Entity.Null)
        {
            RebindSalvage(world, p, found);
            AIBaseStockReader.MoveHeld(holdKey, false, nowMs);
            return false;
        }
        string stationWhere = p.Request?.Where ?? "";
        var itemSnap = ItemFactOf(p.Current);
        AIBaseStockReader.MoveHeld(holdKey, false, nowMs);
        blocksCurrentGoal = ResumesIt(world, player, s, p, SalvageGoal());
        var goneOutcome = MaintenanceResultFact.SalvageStationGone(stationWhere, itemSnap, AIMaintenanceRules.RecordResultRev(p.PostedRev, AIGoals.GoalRevision, blocksCurrentGoal), NowUnix(), 0);
        fact = AIMaintenanceFacts.RenderResult(goneOutcome);
        SettledResult(s, p, goneOutcome, blocksCurrentGoal);
        s.Salvage = null;
        if (!blocksCurrentGoal)
            AIPlanner.RequestReplan(world, player, EventRecord.ReplanSalvageStationGone(stationWhere, itemSnap), false);
        return true;
    }
    private static void ObserveSalvage(World world, Entity player, State s)
    {
        var p = s.Salvage; if (p == null) return;
        RebindSalvage(world, p);
        bool running = AIBody.Current is SalvageSkill skill && skill.Status == SkillStatus.Running && skill.PendingRun == p.Run
            || AIBody.Current is SalvageReturnSkill back && back.Status == SkillStatus.Running && back.PendingRun == p.Run;
        if (running || !p.Posted) return;   // the running skill settles its own steps; an unposted intent is cleared by its Cleanup
        if (QueueReady(world, player, p, false) != null) return;
        // 검수 2절 (a): the salvage request was posted and its skill is gone — settled here by the same rule; the goal
        // it was posted for is done or closed, never taken up again
        if (p.PostedKind == "salvage") { SettleSalvage(world, player, s, p, out _); return; }
        if (p.PostedKind == "take") { SettleReturn(world, player, s, p, out _); return; }
        if (!p.PutConfirmed)
        {
            ObserveSalvagePut(world, player, p);
            if (!p.PutConfirmed) SalvagePutFailed(world, player, s, p);
            return;
        }
        // put and left there (the skill was stopped before the salvage request): still there?
        if (AIInventory.Read(world, p.Request.Station, p.Request.InputSlot, out var inside) && !inside.EqualsExact(p.Current))
        {
            SettledResult(s, p, MaintenanceResultFact.TextOutcome($"분해대 {p.Request.Where} 칸 {p.Request.InputSlot}에 넣어 둔 {AIInventory.Text(p.Current)}이(가) 그 칸에 없음(지금 {AIInventory.Text(inside)}; 누가 꺼냈거나 분해했을 수 있음, 직접 확인). 이 분해 기록을 마침"));
            s.Salvage = null;
        }
    }

    // ---- Batch salvage of the main base's 안 씀 gear ([안 씀] chests and the marked pieces of the others) and maintain_options summary
    internal sealed class UnusedChestCandidate
    {
        public string ChestKey = "";
        public bool InUnused;   // its chest is [안 씀]
        public string Where = "";
        public int2 Tile;
        public int Slot = -1;
        public ContainedObjectsBuffer Item;
        public InventoryStamp Stamp;
        public int ExpectedScrap;
        public float DistSq;
    }

    private sealed class UnusedScan
    {
        public bool Ready;          // the main base's roles were read
        public readonly List<UnusedChestCandidate> Cands = new List<UnusedChestCandidate>();
        public string Why = "";     // why there is no candidate
        public string Left = "";    // the pieces left out, in words ("" none)
    }

    // the main base's pieces a batch salvage may take out now: those of the [안 씀] chests first, then the marked ones of the other chests
    // (AIPlanner.UnusedSalvageMarks), the nearest chest first; none of an item a member's gear sets wait for
    private static UnusedScan ScanUnusedChests(World world, Entity player, ObjectID itemFilter)
    {
        using (AIFrameProf.S("unused.scan"))
        {
            var scan = new UnusedScan();
            if (!AITestSwitches.ChestSortActive) { scan.Why = "상자 분류 정리가 꺼져 있음"; return scan; }
            var roles = AIShare.UnusedMainRoles(world, out string mainId);
            if (mainId == null || roles == null) { scan.Why = "본 기지 상자 용도 표를 읽을 수 없음"; return scan; }
            scan.Ready = true;
            var others = AIPlanner.UnusedSalvageMarks(world, itemFilter == ObjectID.None ? "" : itemFilter.ToString(), out int locked, out string lockedWhy);
            var chests = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in others) chests.Add(GearJudged.ChestOf(k));
            var needed = AIGearSets.Needed(world);
            int deepKept = 0, noSalvage = 0;
            var em = world.EntityManager;
            float2 mePos = AIBody.Pos(world, player).xz;
            var req = new MaintenanceRequest();
            var desc = new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            };
            using (var q = em.CreateEntityQuery(desc))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                for (int ei = 0; ei < ents.Length; ei++)
                {
                    var e = ents[ei];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    var tile = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                    if (AIBaseStockReader.BaseOf(tile.x, tile.y) != mainId) continue;
                    string chestKey = AIPlaces.ObjectId("chest", (em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None).ToString(), tile.x, tile.y);
                    bool inUnused = roles.IsUnused(chestKey);
                    if (!inUnused && !chests.Contains(chestKey)) continue;
                    var v = AIBase.View(world, e, float3.zero);
                    if (v == null) continue;
                    if (!em.HasBuffer<ContainedObjectsBuffer>(e)) continue;
                    var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                    float distSq = math.distancesq(mePos, (float2)tile);
                    string where = $"chest:{tile.x},{tile.y}";
                    for (int i = v.start; i < v.start + v.slots && i < buf.Length; i++)
                    {
                        var it = buf[i];
                        if (it.objectID == ObjectID.None) continue;
                        if (itemFilter != ObjectID.None && it.objectID != itemFilter) continue;
                        string key = GearJudged.ChestKey(chestKey, i - v.start, it.objectID.ToString(), it.variation);
                        if (!inUnused && !others.Contains(key)) continue;
                        if (SalvageKind(world, it) != null || LastTool(world, player, -1, it) != null || !SalvageExpect(world, it, req, out _))
                        {
                            if (AIPlanner.SalvageOk(key, false)) noSalvage++;
                            continue;
                        }
                        if (needed.Contains(it.objectID.ToString())) { if (inUnused) deepKept++; continue; }
                        if (!AIPlanner.SalvageOk(key, inUnused)) { deepKept++; continue; }
                        scan.Cands.Add(new UnusedChestCandidate
                        {
                            ChestKey = chestKey,
                            InUnused = inUnused,
                            Where = where,
                            Tile = tile,
                            Slot = i - v.start,
                            Item = it,
                            Stamp = AIInventory.Stamp(it),
                            ExpectedScrap = req.ExpectedScrap,
                            DistSq = distSq,
                        });
                    }
                }
            }
            scan.Cands.Sort((a, b) =>
            {
                int c = b.InUnused.CompareTo(a.InUnused);
                if (c != 0) return c;
                c = a.DistSq.CompareTo(b.DistSq);
                if (c != 0) return c;
                c = string.CompareOrdinal(a.ChestKey, b.ChestKey);
                if (c != 0) return c;
                return a.Slot.CompareTo(b.Slot);
            });
            scan.Left = AIMaintenanceRules.SalvageLeftWords(deepKept, locked, lockedWhy, noSalvage);
            if (scan.Cands.Count == 0)
                scan.Why = $"본 기지 상자에 분해할 안 씀 {(itemFilter != ObjectID.None ? itemFilter + " " : "")}장비가 없음" + (scan.Left == "" ? "" : $"({scan.Left})");
            return scan;
        }
    }

    private static int CountNonHeldEmptyMainBag(World world, Entity player)
    {
        int start = AIInventory.MainStart(world, player), end = AIInventory.MainEnd(world, player);
        if (end <= start) return 0;
        int held = AIInventory.HeldSlot(world, player);
        AIInventory.ChosenSlots(out int chosenMine, out int chosenWeapon);
        int count = 0;
        for (int i = start; i < end; i++)
        {
            if (i == held || i == chosenMine || i == chosenWeapon) continue;
            if (AIInventory.Read(world, player, i, out var x) && x.objectID == ObjectID.None) count++;
        }
        return count;
    }

    // the first of cands that can be gone for now; one that failed a moment ago is passed over. rests: only such ones are left, the first of them
    // is given back (the rules wait for it) — none (null) with pieces carried already: those are salvaged meanwhile
    private static AICandidate UnusedTakeCandidate(
        World world, Entity player, AIObservation observation, string currentKey,
        GoalSalvageState sg, List<UnusedChestCandidate> cands,
        out bool rests, out StepWhy failKind, out string failWhy)
    {
        rests = false;
        AICandidate resting = null;
        failKind = StepWhy.Stalled;
        failWhy = "본 기지 상자에서 안 씀 장비를 꺼낼 수 없음";
        var stuck = new List<string>();   // each chest passed over and why
        void Stuck(string where, string words)
        {
            string t = string.IsNullOrEmpty(words) ? where : where + " " + words;
            if (!stuck.Contains(t)) stuck.Add(t);
        }
        bool checkFirstRoom = sg != null && sg.Carried.Count == 0;
        string bagNoRoomWhy = null;
        ChestBlock lastBlock = null;
        for (int i = 0; i < cands.Count; i++)
        {
            var c = cands[i];
            var way = AIChestWay.Of(c.Tile);
            if (way.NoWay)
            {
                lastBlock = new ChestBlock(StepWhy.ChestNoWay, "가는 길 실패" + (way.Why == "" ? "" : $"({way.Why})"), true);
                Stuck(c.Where, lastBlock.Words);
                continue;
            }
            if (checkFirstRoom)
            {
                var preReq = new MaintenanceRequest { SourceSlot = -1 };
                if (SalvageExpect(world, c.Item, preReq, out _))
                {
                    string roomWhy = SalvageRoomWhy(world, player, preReq, itemInBag: false);
                    if (roomWhy != null)
                    {
                        if (bagNoRoomWhy == null) bagNoRoomWhy = $"가방 여유 부족으로 분해 결과를 받을 수 없어 꺼내지 않음({roomWhy})";
                        continue;
                    }
                }
            }
            var row = AIInventoryMenu.IdleTakeRow(
                world, player, observation,
                c.Item.objectID, 1, c.Where, currentKey,
                out var block,
                slot: c.Slot, variation: c.Item.variation, dur: c.Item.amount,
                allowed: null, exactSlot: true, ignoreNoWay: true);
            if (row == null || row.inventory == null)
            {
                if (block != null) { lastBlock = block; Stuck(c.Where, block.Words); }
                continue;
            }
            row.inventory.salvageTake = true;
            row.inventory.salvageGoalRev = sg != null ? sg.GoalRev : AIGoals.GoalRevision;
            row.inventory.salvageStamp = c.Stamp;
            row.life = new LifeSelection
            {
                Branch = "inventory",
                Mode = "take",
                Item = c.Item.objectID.ToString(),
                Where = c.Where,
                Slot = c.Slot,
                RequestedCount = 1,
                OfferedCount = 1,
                GoalRevision = AIGoals.GoalRevision,
                Goal = null,
                MatchesGoal = false,
            };
            row.progress = true;
            if (AIBrain.MaintenanceRowRests(row.key, UnityEngine.Time.realtimeSinceStartup)) { if (resting == null) resting = row; continue; }
            failKind = StepWhy.None;
            failWhy = "";
            return row;
        }
        if (resting != null)
        {
            rests = true;
            return checkFirstRoom ? resting : null;
        }
        if (lastBlock != null)
        {
            failKind = lastBlock.Kind != StepWhy.None ? lastBlock.Kind : StepWhy.Stalled;
            failWhy = $"안 씀 장비 {cands.Count}개를 꺼낼 수 없음 — {string.Join(" · ", stuck)}";
        }
        else if (bagNoRoomWhy != null)
        {
            failKind = StepWhy.BagNoRoom;
            failWhy = bagNoRoomWhy;
        }
        return null;
    }

    static partial void FillUnusedSalvageSummary(World world, Entity player, MaintainOptionsSnapshot snap)
    {
        if (snap == null || !AITestSwitches.ChestSortActive) return;
        var scan = ScanUnusedChests(world, player, ObjectID.None);
        if (scan.Cands.Count == 0) return;
        var cands = scan.Cands;
        int totalScrap = 0;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < cands.Count; i++)
        {
            totalScrap += Math.Max(0, cands[i].ExpectedScrap);
            string name = cands[i].Item.objectID.ToString();
            if (snap.UnusedSalvageSamples.Count < 3 && seenNames.Add(name))
                snap.UnusedSalvageSamples.Add(name);
        }
        snap.UnusedSalvageCount = cands.Count;
        snap.UnusedSalvageScrap = totalScrap;
    }
}
