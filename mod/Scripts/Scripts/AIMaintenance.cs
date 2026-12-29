// Single-item maintenance through the normal game cost helpers and UI requests. No inventory data is written here.
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

public sealed class MaintenanceCost
{
    public ObjectID Item;
    public int Needed;
    public AIRepairFacts.CostStock Stock;
    public int Available => Stock.Available;
    public int FarTotal;     // what farther shared chests can give, counted when it lacks here
    public bool FarCovers;   // they can give all that lacks
    public bool ToGet => AIRepairFacts.StillToGet(Needed, Available, FarCovers);
}

public sealed class MaintenanceRequest
{
    public string Mode, Where, Key, NormalizedKey;
    public string Owner;
    public World World;
    public LifeSelection Selection;
    public Entity Player, Station;
    public int SourceSlot = -1, InputSlot = -1;
    public SlotPin Pin;   // the goal's pin of the piece in SourceSlot (null: the goal has none)
    public bool SourceGear;
    public int2 Tile;
    public ContainedObjectsBuffer BeforeItem, BeforeInput;
    public int BeforeAmount, ExpectedAmount, BeforeLevel, ExpectedLevel;
    public long PendingRun;
    public readonly List<MaintenanceCost> Costs = new List<MaintenanceCost>();
    public List<Entity> NearChests;   // the chests the station draws from, read when a cost needs more than the bag
    // salvage (2026-11-11): what the game's formula gives for this exact item (shown before the choice, compared after),
    // and whether this request continues an item this character already put into the station (no second put).
    public int ExpectedScrap;
    public bool Resume;
    public readonly List<(ObjectID item, int min, int max)> Parts = new List<(ObjectID, int, int)>();
}

public static partial class AIMaintenance
{
    private sealed class State
    {
        public World World;
        public Entity Player;
        public long NextRun;
        public Pending Pending;   // upgrade / recover (the item put into a forge)
        public Pending Repair;    // a posted repair (no item input): kept apart so a repair is not blocked by a forge pending
        public Pending Salvage;   // a salvage (2026-11-11): the item put into the station's own slot, then the salvage request
        public SalvageEnd SalvageEnded;    // the goal whose one salvage request was posted, and how it came out
        public SalvagePin SalvagePinned;   // the piece of the one-piece salvage goal, fixed when the goal was set
        public int LastResultRev = -1;
        public MaintenanceShortageFact LastShortage;
        public MaintenanceResultFact LastResultFact;
        // What the repair / reinforce goal of that revision spends, by item name.
        public readonly Dictionary<string, int> GoalCostNeed = new Dictionary<string, int>(StringComparer.Ordinal);
        public int GoalCostRev = -1;
        public GoalRepairState RepairGoal;
        public GoalSalvageState SalvageGoal;
        public string LastResult
        {
            get => AIMaintenanceFacts.RenderResult(LastResultFact);
            set => RecordCheckFail(this, value);
        }
    }
    private static readonly Dictionary<AIAgent, State> States = new Dictionary<AIAgent, State>();
    private static State Sync(World world, Entity player)
    {
        var owner = AIAgent.Cur;
        if (!States.TryGetValue(owner, out var s) || !ReferenceEquals(s.World, world) || s.Player != player)
            States[owner] = s = new State { World = world, Player = player };
        return s;
    }
    public static void Reset() { States.Remove(AIAgent.Cur); }
    internal static ObjectID Facility(string mode) => AIMaintenanceRules.FacilityName(mode) == nameof(ObjectID.SalvageAndRepairStation) ? ObjectID.SalvageAndRepairStation : ObjectID.UpgradeForge;
    private static string Where(ObjectID id, int2 tile) => $"station:{id}@{tile.x},{tile.y}";
    private static bool ItemMatches(string selector, ObjectID item) => string.IsNullOrEmpty(selector) || selector.Split('#')[0] == item.ToString();
    private static bool SameObject(ContainedObjectsBuffer a, ContainedObjectsBuffer b) => a.objectID == b.objectID && a.auxDataIndex == b.auxDataIndex && a.objectID != ObjectID.None;
    private static Dictionary<ObjectID, int> Main(World world, Entity player)
    {
        var result = new Dictionary<ObjectID, int>();
        foreach (int slot in AIInventory.CarriedSlots(world, player))   // main + worn pouches: the game pays costs from the player's whole buffer (review L13; chests 미확인)
            if (AIInventory.Read(world, player, slot, out var item) && item.objectID != ObjectID.None)
            { result.TryGetValue(item.objectID, out int n); result[item.objectID] = n + AIInventory.Quantity(item); }
        return result;
    }
    private static MaintenanceMaterialDelta[] ReadMaterialDeltas(World world, Entity player, Pending pending)
    {
        var now = Main(world, player);
        var costs = pending?.Request?.Costs;
        if (costs == null || costs.Count == 0) return Array.Empty<MaintenanceMaterialDelta>();
        var deltas = new MaintenanceMaterialDelta[costs.Count];
        for (int i = 0; i < costs.Count; i++)
        {
            var cost = costs[i];
            pending.MaterialsBefore.TryGetValue(cost.Item, out int before);
            now.TryGetValue(cost.Item, out int after);
            int nearAfter = -1;
            if (!pending.NearBefore.TryGetValue(cost.Item, out int nearBefore)) nearBefore = -1;
            else if (!TryNearCount(world, pending.NearChests, cost.Item, out nearAfter)) nearAfter = -1;
            deltas[i] = new MaintenanceMaterialDelta(cost.Item.ToString(), before, after, cost.Needed, nearBefore, nearAfter);
        }
        return deltas;
    }
    // false when one of the chests cannot be read now.
    private static bool TryNearCount(World world, List<Entity> chests, ObjectID item, out int count)
    {
        count = 0;
        if (chests == null) return false;
        foreach (var chest in chests) { if (!AIInventory.TryChestCount(world, chest, item, -1, out int n)) return false; count += n; }
        return true;
    }
    private static string MaterialChanges(World world, Entity player, Pending pending)
        => AIMaintenanceFacts.RenderMaterialChanges(ReadMaterialDeltas(world, player, pending));
    // stock: the costs counted right before the request is posted.
    private static void BeforeMaterials(World world, Entity player, Pending pending, MaintenanceRequest stock)
    {
        pending.MaterialsBefore.Clear(); pending.NearBefore.Clear(); pending.NearChests = stock.NearChests;
        var all = Main(world, player);
        foreach (var cost in pending.Request.Costs) { all.TryGetValue(cost.Item, out int amount); pending.MaterialsBefore[cost.Item] = amount; }
        foreach (var cost in stock.Costs) if (cost.Needed > cost.Stock.Bag) pending.NearBefore[cost.Item] = cost.Stock.Near;
    }
    private static bool Station(World world, Entity player, Entity station, ObjectID id, out int2 tile, out int input, out string why)
    {
        tile = default; input = -1; why = "정비 시설 미확인";
        var em = world.EntityManager;
        if (!em.Exists(station) || !em.HasComponent<ObjectDataCD>(station) || em.GetComponentData<ObjectDataCD>(station).objectID != id || !em.HasComponent<LocalTransform>(station)) return false;
        tile = AIBody.TileOf(em.GetComponentData<LocalTransform>(station).Position);
        if (!AIVision.CanSee(AIBody.Pos(world, player), tile)) { why = "선택 정비 시설이 현재 관측 밖"; return false; }
        if (!em.HasComponent<CraftingCD>(station)) { why = "선택 시설의 runtime CraftingCD 없음"; return false; }
        if (id == ObjectID.UpgradeForge)
        {
            // D5 (2026-11-10 가방상자-결함수정): the forge holds nothing. Its UI's one slot is the player's own upgrade slot
            // (UpgradeSlotCD; UpgradeSlotHandler.cs:13-17, UpgradeForgeUI.Upgrade), and the forge is only the crafting entity
            // of Create.Upgrade(player, player, forge, upgradeSlot, …) (CraftingHandler.Upgrade).
            input = AIInventory.UpgradeSlot(world, player);
            if (input < 0) { why = "플레이어 업그레이드 칸(UpgradeSlotCD) 없음"; return false; }
            if (!AIInventory.Read(world, player, input, out _)) { why = "플레이어 업그레이드 칸을 읽을 수 없음"; return false; }
        }
        why = null; return true;
    }
    // Enumerates server entities matching kind with ObjectDataCD and LocalTransform; optionally includes disabled entities.
    private static List<(Entity entity, float3 pos)> FindStations(World world, ObjectID kind, bool includeDisabled = false)
    {
        var result = new List<(Entity, float3)>();
        var em = world.EntityManager;
        var desc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            Options = includeDisabled ? EntityQueryOptions.IncludeDisabledEntities : default(EntityQueryOptions),
        };
        using (var q = em.CreateEntityQuery(desc))
        using (var entities = q.ToEntityArray(Allocator.Temp))
            foreach (var e in entities)
                if (!(em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e))
                    && em.GetComponentData<ObjectDataCD>(e).objectID == kind)
                    result.Add((e, em.GetComponentData<LocalTransform>(e).Position));
        return result;
    }
    private static List<(Entity entity, ObjectID id, int2 tile)> Stations(World world, Entity player, string mode)
    {
        var result = new List<(Entity, ObjectID, int2)>(); ObjectID wanted = Facility(mode);
        foreach (var (entity, _) in FindStations(world, wanted))
            if (Station(world, player, entity, wanted, out var tile, out _, out _)) result.Add((entity, wanted, tile));
        return result;
    }
    // The public game helper supplies costs; this method only copies its result and compares main inventory quantities.
#pragma warning disable CS0618 // The approved runtime entry is the game's public PugQuerySystem singleton/lookup API.
    // What is needed and the bag's count: no chest and no share is read (the report's repair costs). A request is judged on ReadUsableCosts.
    public static bool ReadCosts(World world, Entity player, Entity station, string mode, ContainedObjectsBuffer item, MaintenanceRequest request, out string why)
    {
        if (!AIMaintenanceRules.CostGoal(true, mode)) { why = "이 정비 mode에는 새 비용/정비 요청이 없음"; return false; }
        why = "게임 비용 lookup/DB 미확인";
        try
        {
            var query = world.GetExistingSystemManaged<PugQuerySystem>();
            if (query == null || !query.TryGetSingleton<PugDatabase.DatabaseBankCD>(out var database)) return false;
            var levels = query.GetBufferLookup<LevelEntitiesBuffer>(true);
            var durability = query.GetComponentLookup<DurabilityCD>(true);
            var level = query.GetComponentLookup<LevelCD>(true);
            var contained = query.GetBufferLookup<ContainedObjectsBuffer>(true);
            var inventoriesLookup = query.GetBufferLookup<InventoryBuffer>(true);
            Entity primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, database.databaseBankBlob, item.variation);
            if (primary == Entity.Null) return false;
            using (var inventories = new NativeList<Entity>(Allocator.Temp))
            {
                inventories.Add(player);
                if (AIMaintenanceRules.InPlace(mode))
                {
                    bool reinforce = mode == "reinforce";
                    if (!durability.TryGetComponent(primary, out var d) || !InventoryUtility.CanBeRepaired(primary, item, levels, durability, reinforce)) { why = reinforce ? "장비가 강화 대상이 아니거나 이미 최대로 강화됨" : "장비가 일반 수리 대상이 아니거나 이미 최대 내구도"; return false; }
                    request.BeforeAmount = item.amount; request.ExpectedAmount = AIMaintenanceRules.TargetAmount(mode, d.maxDurability);
                    if (item.amount >= request.ExpectedAmount) { why = reinforce ? AIMaintenanceRules.ReinforcedFull(item.amount, d.maxDurability) : "이미 최대 내구도"; return false; }
                    using (var costs = InventoryUtility.GetCraftingMaterialInfosForRecipe(database, contained, inventoriesLookup,
                        query.GetComponentLookup<AnvilCD>(true), query.GetComponentLookup<ObjectDataCD>(true), query.GetBufferLookup<SummarizedConditionsBuffer>(true),
                        durability, query.GetComponentLookup<PrioritizedRepairMaterialCD>(true), level,
                        new ObjectWithAmount { objectID = item.objectID, amount = item.amount }, default, inventories, 1, true, reinforce, station, player, Allocator.Temp))
                    { if (!costs.IsCreated) return false; CopyCosts(world, player, request, costs); }
                }
                else
                {
                    if (!InventoryUtility.CanBeUpgraded(levels, query.GetComponentLookup<ObjectCategoryTagsCD>(true), primary) || !level.TryGetComponent(primary, out var l)) { why = "장비의 레벨 업그레이드 규칙 미확인"; return false; }
                    request.BeforeLevel = item.variation > 0 ? item.variation : l.level; request.ExpectedLevel = request.BeforeLevel + 1;
                    if (request.BeforeLevel >= LevelScaling.GetMaxLevel()) { why = "이미 최대 레벨"; return false; }
                    if (!query.TryGetSingleton<UpgradeCostsTableCD>(out var table)) { why = "업그레이드 비용표 미확인"; return false; }
                    using (var costs = InventoryUtility.GetCraftingMaterialInfosForUpgrade(contained, inventoriesLookup, database, table, request.ExpectedLevel, inventories, 1, Allocator.Temp))
                    { if (!costs.IsCreated) return false; CopyCosts(world, player, request, costs); }
                }
            }
            why = null; return true;
        }
        catch (Exception e) { why = "게임 비용 미확인: " + e.GetType().Name; return false; }
    }
    private static void CopyCosts(World world, Entity player, MaintenanceRequest request, NativeList<PugDatabase.MaterialInfoData> data)
    {
        request.Costs.Clear(); var main = Main(world, player); var needs = new Dictionary<ObjectID, int>();
        for (int i = 0; i < data.Length; i++) { needs.TryGetValue(data[i].objectID, out int n); needs[data[i].objectID] = n + data[i].amountNeeded; }
        var ids = new List<ObjectID>(needs.Keys); ids.Sort((a, b) => ((int)a).CompareTo((int)b));
        foreach (var id in ids) { main.TryGetValue(id, out int amount); request.Costs.Add(new MaintenanceCost { Item = id, Needed = needs[id], Stock = new AIRepairFacts.CostStock { Bag = amount } }); }
    }
    // The costs with what the request may spend at the station: my part of the bag and of the chests the station draws from.
    public static bool ReadUsableCosts(World world, Entity player, Entity station, string mode, ContainedObjectsBuffer item, MaintenanceRequest request, out string why)
    {
        request.NearChests = null;
        if (!ReadCosts(world, player, station, mode, item, request, out why)) return false;
        foreach (var cost in request.Costs) CountStock(world, station, player, request, cost);
        return true;
    }
    // The game pays a facility request from the player's inventory, then from the chests round the station (InventoryUpdateSystem
    // ProcessCraftingJob; AICraft.CraftChests): both counted as the shares let me use them — others' share I carry left out, and of the
    // chests what AIShare.PressAvailable gives. The chests are looked into when my part of the bag is short, or always.
    private static void CountStock(World world, Entity station, Entity player, MaintenanceRequest request, MaintenanceCost cost, bool always = false)
    {
        string item = cost.Item.ToString(); var s = cost.Stock;
        try { s.Owed = Math.Min(s.Bag, AIShare.OwedCount(item)); } catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: owed read failed (counted as mine)", e); }
        if (always || s.BagMine < cost.Needed)
        {
            if (request.NearChests == null) request.NearChests = AICraft.CraftChests(world, player, station);
            s.NearChests = request.NearChests.Count;
            foreach (var chest in request.NearChests) if (AIInventory.TryChestCount(world, chest, cost.Item, -1, out int n)) s.Near += n;
            s.NearMine = s.Near;
            if (s.Near > 0)
                try
                {
                    var tile = AIBody.TileOf(world.EntityManager.GetComponentData<LocalTransform>(station).Position);
                    s.NearMine = (int)Math.Max(0L, Math.Min(s.Near, AIShare.PressAvailable(item, tile.x, tile.y, s.Bag, s.Near, cost.Needed, out _) - s.BagMine));
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: near chest share read failed (counted as mine)", e); }
        }
        cost.Stock = s;
    }
    // The bag is drawn first, so a need past my part of it would spend others' share I carry: no request until that share is deposited
    // (AIShare.DepositFirst — AIPlanner.DepositFirstRecheck puts the deposit before the running step).
    private static FailureReasonFact? DepositFirstFact(MaintenanceRequest costs, string mode, out string item)
    {
        item = "";
        foreach (var c in costs.Costs)
        {
            var fact = DepositFirstFor(c.Item.ToString(), c.Needed, c.Stock.Bag, c.Stock.Owed, mode);
            if (fact.HasValue) { item = c.Item.ToString(); return fact; }
        }
        return null;
    }
    private static FailureReasonFact? DepositFirstFor(string item, int need, int bag, int owed, string mode)
    {
        if (!AIShareRules.MustDepositBeforeUse(need, bag, owed)) return null;
        string why = AIPlanShare.MaintainDepositFirstText(item, bag, owed, mode);
        AIShare.DepositFirst(item, why);
        return FailureReasonFact.Fixed(why, AIPlanShare.MaintainDepositFirstShape(item, mode));
    }
    private static bool CostsEqual(MaintenanceRequest a, MaintenanceRequest b)
    {
        if (a.Costs.Count != b.Costs.Count || a.ExpectedAmount != b.ExpectedAmount || a.BeforeLevel != b.BeforeLevel || a.ExpectedLevel != b.ExpectedLevel) return false;
        for (int i = 0; i < a.Costs.Count; i++) if (a.Costs[i].Item != b.Costs[i].Item || a.Costs[i].Needed != b.Costs[i].Needed) return false;
        return true;
    }
    // TEST ONLY (/ai maintcost <slot> [repair|reinforce|upgrade], 치트모드-전투보완 9; behind testcmds.on): what the game says a repair,
    // reinforcement or upgrade of the item in that slot costs (ReadUsableCosts, the same read the maintenance choice uses) at the nearest
    // facility of that mode on the server — in view or not; the facility's where word is given for /ai goal 정비.
    // Reads only: nothing is queued and no pending state is touched.
    public static string TestOnlyCost(World world, Entity player, int slot, string mode, out string log)
    {
        var em = world.EntityManager;
        if (!AIInventory.Read(world, player, slot, out var item) || item.objectID == ObjectID.None) { log = $"slot={slot} mode={mode} result='empty slot'"; return $"{slot}번 칸에 물품 없음"; }
        bool eligible = Eligible(world, player, slot, mode, out _, out bool gear);
        ObjectID wanted = Facility(mode);
        Entity station = Entity.Null; int2 tile = default; float best = float.MaxValue; float3 me = AIBody.Pos(world, player);
        foreach (var (e, pos) in FindStations(world, wanted))
        {
            if (em.HasComponent<PlayerGhost>(e)) continue;
            float d = math.distance(pos.xz, me.xz);
            if (d < best) { best = d; station = e; tile = AIBody.TileOf(pos); }
        }
        if (station == Entity.Null) { log = $"slot={slot} mode={mode} item={item.objectID} result='no {wanted} on the server'"; return $"{slot}번 칸 {AIInventory.Text(item)}: 서버에 {wanted} 없음(비용은 시설이 있어야 읽음)"; }
        string where = Where(wanted, tile);
        bool seen = AIVision.CanSee(me, tile);
        var request = new MaintenanceRequest { Mode = mode, World = world, Player = player, SourceSlot = slot, SourceGear = gear, BeforeItem = item, Station = station, Tile = tile, Where = where };
        if (!ReadUsableCosts(world, player, station, mode, item, request, out string why))
        {
            log = $"slot={slot} mode={mode} item={item.objectID} where='{where}' seen={seen} eligible={eligible} result='{why}'";
            return $"{slot}번 칸 {AIInventory.Text(item)} {mode}: 비용 못 읽음 — {why} (시설 {where}{(seen ? "" : ", 지금 안 보임")})";
        }
        string missing = Missing(request);
        bool inPlace = AIMaintenanceRules.InPlace(mode);
        string effect = inPlace ? $"내구 {request.BeforeAmount} -> {request.ExpectedAmount}" : $"레벨 {request.BeforeLevel} -> {request.ExpectedLevel}";
        log = $"slot={slot} mode={mode} item={item.objectID} where='{where}' seen={seen} eligible={eligible} costs=[{CostsText(request)}] missing=[{missing ?? ""}] before={(inPlace ? request.BeforeAmount : request.BeforeLevel)} after={(inPlace ? request.ExpectedAmount : request.ExpectedLevel)}";
        return $"{slot}번 칸 {AIInventory.Text(item)} {mode}: 비용 {CostsText(request)}; {effect}; {(missing == null ? "재료 충분" : missing)}; 시설 where={where}{(seen ? "" : "(지금 안 보임)")}{(eligible ? "" : "; 이 칸·물품은 정비 선택 대상이 아님(착용 중·쌓이는 물품 등)")}";
    }
    private static string Missing(MaintenanceRequest request) => MissingFact(request)?.Text;
    private static FailureReasonFact? MissingFact(MaintenanceRequest request)
    {
        var missing = new List<string>();
        var shapes = new List<string>();
        foreach (var cost in request.Costs)
            if (cost.Available < cost.Needed)
            {
                missing.Add(AIRepairFacts.LackWords(cost.Item.ToString(), cost.Needed, cost.Stock, out string shape));
                shapes.Add(shape);
            }
        return missing.Count == 0 ? (FailureReasonFact?)null : FailureReasonFact.Fixed(string.Join(", ", missing), string.Join(", ", shapes));
    }
    // One lacking cost item over the shared chests a walk may take it from.
    private sealed class FetchPlan
    {
        public MaintenanceCost Cost;
        public int First, ShortBy;   // what this request lacks; what the errand asks for
        public List<AIRepairFacts.ScrapChest> Chests;
        public AIRepairFacts.ScrapPlan Plan;
        public bool RouteLimited;
        public string Item => Cost.Item.ToString();
    }
    // The chests the station draws from are counted in the cost already and need no walk: they are left out of the chests, and the part of
    // the shares used there out of what the walk may take.
    private static FetchPlan PlanFetch(World world, Entity player, MaintenanceRequest request, MaintenanceCost cost, int shortBy, int2 station, int2 me)
    {
        var p = new FetchPlan { Cost = cost, First = cost.Needed - cost.Available, Chests = new List<AIRepairFacts.ScrapChest>() };
        p.ShortBy = Math.Max(p.First, shortBy);
        var em = world.EntityManager; var near = new HashSet<int2>();
        if (request.NearChests != null) foreach (var e in request.NearChests) near.Add(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position));
        foreach (var m in AIBase.BaseChests())
        {
            if (m == null || near.Contains(m.tile)) continue;
            int seen = AIInventoryMenu.TakeStock(world, player, m, cost.Item, out var visible);
            int may = seen > 0 ? AIInventory.ShareTakeCap(m.tile, cost.Item, seen, seen, record: false) : 0;
            p.Chests.Add(new AIRepairFacts.ScrapChest {
                Key = $"chest:{m.tile.x},{m.tile.y}", X = m.tile.x, Y = m.tile.y, Seen = seen, May = may,
                Live = visible != Entity.Null, OpenedUnix = m.openedUnix,
                NoWay = seen > 0 && AIChestStock.NoWayAt(m.tile.x, m.tile.y)
            });
        }
        int usable = -1, rest = int.MaxValue;
        try
        {
            int nearShared = AIShare.NearShared(p.Item, station.x, station.y, cost.Stock.Near), nearUsed = Math.Max(0, cost.Stock.NearMine - (cost.Stock.Near - nearShared));
            usable = AIRepairFacts.FarShare(AIShare.Usable(p.Item).MineChestNow, AIShare.UsableNear(p.Item).MineChestNow, nearUsed, out rest);
        }
        catch { }
        p.Plan = AIRepairFacts.PlanScrap(p.Chests, p.ShortBy, station.x, station.y, me.x, me.y, usable);
        p.RouteLimited = AIRepairFacts.RouteLimited(p.Plan, p.Chests, p.First, rest);
        cost.FarTotal = p.Plan.Total;
        cost.FarCovers = p.Plan.Total >= p.First;
        return p;
    }
    private static bool SharedBasesRead()
    {
        try
        {
            var bases = AIShare.SharedBases();
            if (bases.Count == 0) return false;
            for (int bi = 0; bi < bases.Count; bi++)
                if (!AIBaseStockReader.State.Bases.TryGetValue(bases[bi].Id, out var bs) || !bs.Read || bs.Stale || bs.NoneFound) return false;
            return true;
        }
        catch { return false; }
    }
    // A shared-chest errand for a repair / reinforce request that lacks materials: one item a time, and only when every lacking item can be
    // had. shortBy: what the whole queue lacks of each item (an item not in it, or null: this request only). null: none (block says why).
    private static AICandidate MaterialFetch(World world, Entity player, AIObservation observation, string currentKey, MaintenanceRequest request, LifeSelection chosen, int2 station, out string words, out ChestBlock block, Dictionary<ObjectID, int> shortBy = null)
    {
        words = "";
        block = null;
        var lacking = request.Costs.FindAll(c => c.Available < c.Needed);
        if (lacking.Count == 0) return null;
        if (observation == null) observation = AIObservation.Take(world, player, false);
        int2 me = AIBody.TileOf(observation.pos);
        bool basesConfirmed = SharedBasesRead();
        var plans = lacking.ConvertAll(c => PlanFetch(world, player, request, c, shortBy != null && shortBy.TryGetValue(c.Item, out int queue) ? queue : -1, station, me));
        ChestBlock BlockOf(FetchPlan p, ChestBlocks refused, bool routeLimited)
            => AIRepairFacts.ScrapBlock(p.Plan, p.Chests, p.First, routeLimited, refused, NowUnix(), basesConfirmed, p.Item, p.Cost.Stock);
        var cannot = plans.FindAll(p => p.Plan.Total < p.First);
        if (cannot.Count > 0)
        {
            block = AIRepairFacts.ShortBlock(cannot.ConvertAll(p => BlockOf(p, new ChestBlocks(), p.RouteLimited)));
            return null;
        }
        var next = plans[0]; var blocks = new ChestBlocks();
        foreach (var c in next.Plan.Order)
        {
            int take = Math.Min(next.ShortBy, Math.Min(c.May, c.Seen));
            var row = AIInventoryMenu.IdleTakeRow(world, player, observation, next.Cost.Item, take, c.Key, currentKey, out var refused, allowed: c.May);
            if (row == null) { c.Note(blocks, refused, next.Item); continue; }
            words = AIRepairFacts.FetchWords(row.itemCount, c.Key, next.ShortBy, chosen.Mode, next.Item);
            row.life = AIRepairFacts.FetchLife(chosen, row.itemCount, next.Item);
            AIPlayerSpikeMod.Log($"MAINT {AIAgent.Cur?.Name}: {chosen.Mode} short of {next.Item} {next.ShortBy} — take {row.itemCount} from {c.Key} (chests give {next.Plan.Total})");
            return row;
        }
        block = BlockOf(next, blocks, false);
        return null;
    }
    private static string ReportMissing(State s, MaintenanceRequest request, LifeSelection chosen, string missing, ChestBlock block)
    {
        bool scrapShort = request.Costs.Exists(c => c.Item == ObjectID.ScrapPart && c.ToGet);
        string hint = AIReportGear.ShortageHint(chosen.Mode, scrapShort, block);
        string msg = $"{chosen.Where} 장비 {AIInventory.Text(request.BeforeItem)}: 실제 비용 {CostsText(request)}" + (missing == "" ? "" : "; " + missing);
        if (block != null) msg += "; " + block.Words;
        if (hint != "") msg += ". " + hint;
        RecordShortage(s, msg, AIRepairFacts.NeedsMaterials(block) ? BuildShortageFact(request, chosen, NowUnix(), AIGoals.GoalRevision) : null);
        return msg;
    }
    // What the active repair / reinforce goal spends, kept while that goal is open: totals what the whole queue needs (null: this request only).
    private static void NoteGoalCost(State s, MaintenanceRequest request, Dictionary<ObjectID, int> totals = null)
    {
        s.GoalCostNeed.Clear(); s.GoalCostRev = AIGoals.GoalRevision;
        foreach (var c in request.Costs) s.GoalCostNeed[c.Item.ToString()] = c.Needed;
        if (totals != null) foreach (var t in totals) s.GoalCostNeed[t.Key.ToString()] = t.Value;
    }
    // Whether a chest take of item is the maintenance goal's own errand: ScrapPart, or a cost item read under the goal of now.
    internal static bool IsFetchItem(ObjectID item)
        => item == ObjectID.ScrapPart || item != ObjectID.None && AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s)
            && s.GoalCostRev == AIGoals.GoalRevision && s.GoalCostNeed.ContainsKey(item.ToString());
    // The cost items this member's active repair / reinforce goal is about to spend: tidy keeps them in the bag while that goal is open
    // (AIBasePlan.Carried adds it: the one 'not tidied' count every tidy path reads), others' share of them left free to be deposited.
    internal static int RepairKeep(string member, string item)
    {
        try
        {
            var me = AIAgent.Cur; if (me == null || member != me.Name) return 0;
            if (!States.TryGetValue(me, out var s) || s.GoalCostRev != AIGoals.GoalRevision || !s.GoalCostNeed.TryGetValue(item, out int need)) return 0;
            var g = AIGoals.Goal;
            int bag = 0; foreach (var kv in Main(s.World, s.Player)) if (kv.Key.ToString() == item) bag = kv.Value;
            return AIRepairFacts.KeepFor(g != null && g.IsReal && g.kind == GoalKind.Maintenance, g?.mode, s.GoalCostRev == AIGoals.GoalRevision, need, Math.Max(0, bag - AIShare.OwedCount(item)));
        }
        catch { return 0; }
    }
    private static string CostsText(MaintenanceRequest request) => request.Costs.Count == 0 ? "게임 helper 비용0" : string.Join(", ", request.Costs.ConvertAll(c => AIRepairFacts.CostWords(c.Item.ToString(), c.Needed, c.Stock)));
    private static string Identity(ContainedObjectsBuffer item) => $"{item.objectID}:v{item.variation}:a{item.auxDataIndex}:n{item.amount}:u{item.variationUpdateCount}";
    private static string IdentityShape(ContainedObjectsBuffer item) => $"{item.objectID}:v#:a#:n#:u#";
    private static bool Eligible(World world, Entity player, int slot, string mode, out ContainedObjectsBuffer item, out bool gear)
    {
        item = default;
        gear = !AIInventory.IsCarried(world, player, slot);
        if (!AIInventory.Can(world, player, slot, SlotAct.Own) || !AIInventory.Read(world, player, slot, out item) || item.objectID == ObjectID.None || AIInventory.Info(item)?.isStackable != false) return false;
        try
        {
            var q = world.GetExistingSystemManaged<PugQuerySystem>();
            if (q == null || !q.TryGetSingleton<PugDatabase.DatabaseBankCD>(out var bank)) return false;
            var primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob, item.variation);
            return AIMaintenanceRules.InPlace(mode) ? InventoryUtility.CanBeRepaired(primary, item, q.GetBufferLookup<LevelEntitiesBuffer>(true), q.GetComponentLookup<DurabilityCD>(true), mode == "reinforce")
                : InventoryUtility.CanBeUpgraded(q.GetBufferLookup<LevelEntitiesBuffer>(true), q.GetComponentLookup<ObjectCategoryTagsCD>(true), primary);
        }
        catch { return false; }
    }
#pragma warning restore CS0618
    public static string CheckGoal(World world, Entity player, ObjectID item, int slot, string mode, string where)
        => CheckGoal(world, player, item, slot, mode, where, null, false, null);

    public static string CheckGoal(World world, Entity player, ObjectID item, int slot, string mode, string where, int[] slots, bool all, string from = null)
    {
        if (!AIMaintenanceRules.Mode(mode)) return "정비 mode는 " + AIMaintenanceRules.Modes + "만 가능";
        var state = Sync(world, player); ObservePending(world, player, state);
        switch (mode)
        {
            case "salvage":
            {
                if (from == "unused")
                {
                    if (!AITestSwitches.ChestSortActive) return "상자 분류 정리가 꺼져 있어 안 씀 장비 일괄 분해를 쓸 수 없음";
                    AIPlanner.UnusedMatch(world, player, chests: true);
                    var scan = ScanUnusedChests(world, player, item);
                    if (scan.Cands.Count == 0) return scan.Why;
                    break;
                }
                if (slots != null && slots.Length > 0)
                {
                    int batchUsableMiners = 0, batchUsableWeapons = 0;
                    for (int i = 0; i < slots.Length; i++)
                    {
                        int sl = slots[i];
                        if (!AIInventory.Read(world, player, sl, out var atSl) || atSl.objectID == ObjectID.None)
                            return $"지정한 분해 슬롯 {sl}에 분해할 물건이 없음";
                        string slWhy = SalvageSlot(world, player, sl, atSl.objectID.ToString(), sl, out var checkedItem);
                        if (slWhy != null) return $"슬롯 {sl}({atSl.objectID}): {slWhy}";
                        var slInfo = AIInventory.Info(checkedItem);
                        if (slInfo != null && !PlayerController.ItemIsBroken(checkedItem.objectData))
                        {
                            if (AIHandCapabilities.Mines(slInfo.objectType.ToString(), checkedItem.objectID.ToString())) batchUsableMiners++;
                            if (AIHandCapabilities.IsWeapon(slInfo.objectType.ToString())) batchUsableWeapons++;
                        }
                    }
                    if (batchUsableMiners > 0 || batchUsableWeapons > 0)
                    {
                        int totalMiners = 0, totalWeapons = 0;
                        foreach (int ci in AIInventory.CarriedSlots(world, player))
                        {
                            if (!AIInventory.Read(world, player, ci, out var other) || other.objectID == ObjectID.None || PlayerController.ItemIsBroken(other.objectData)) continue;
                            var oInfo = AIInventory.Info(other); if (oInfo == null) continue;
                            if (AIHandCapabilities.Mines(oInfo.objectType.ToString(), other.objectID.ToString())) totalMiners++;
                            if (AIHandCapabilities.IsWeapon(oInfo.objectType.ToString())) totalWeapons++;
                        }
                        if (batchUsableMiners > 0 && totalMiners - batchUsableMiners <= 0)
                            return "지정한 slots를 모두 분해하면 쓸 수 있는 곡괭이(캐는 도구)가 하나도 남지 않음 — 하나 이상 남겨야 함";
                        if (batchUsableWeapons > 0 && totalWeapons - batchUsableWeapons <= 0)
                            return "지정한 slots를 모두 분해하면 쓸 수 있는 무기가 하나도 남지 않음 — 하나 이상 남겨야 함";
                    }
                    break;
                }
                string name = item == ObjectID.None ? null : item.ToString();
                string form = AIMaintenanceRules.SalvageForm(name, slot); if (form != null) return form;
                var parked = state.Salvage;
                bool parkedNames = parked != null && parked.PutConfirmed && parked.Request.BeforeItem.objectID == item && parked.Request.SourceSlot == slot;
                bool slotHolds = AIInventory.Read(world, player, slot, out var atSlot) && atSlot.objectID == item;
                if (AIMaintenanceRules.SalvageGoalResumes(parkedNames, slotHolds))
                {
                    string last = parked.PostedKind == "put" ? LastTool(world, player, -1, parked.Current) : null;
                    if (last != null) return $"분해대에 넣어 둔 {AIInventory.Text(parked.Current)}: {last}";
                }
                else { string target = SalvageSlot(world, player, slot, name, slot, out _); if (target != null) return target; }
                break;
            }
            case "recover":
                return state.Pending?.PutConfirmed == true && (item == ObjectID.None || item == state.Pending.Request.BeforeItem.objectID)
                    && (slot < 0 || state.Pending.Leftover != null || slot == state.Pending.Request.SourceSlot) && AIMaintenanceRules.WhereMatches(where, state.Pending.Request.Where)
                    ? null : "현재 캐릭터가 정상 투입을 확인한 해당 장비/시설의 pending 물품 없음";
            case "upgrade":
            {
                string upForm = AIMaintenanceRules.UpgradeForm(item == ObjectID.None ? null : item.ToString(), slot);
                if (upForm != null) return upForm;
                if (!AIInventory.Can(world, player, slot, SlotAct.Own) || !AIInventory.Read(world, player, slot, out var selected) || selected.objectID != item)
                    return "지정한 현재 장비 슬롯/품목이 일치하지 않음";
                break;
            }
            case "reinforce":
            {
                if (AIMaintenanceRules.BatchInPlace(mode, slots, all))
                {
                    string batch = CheckReinforceBatch(world, player, item, slots, all);
                    if (batch != null) return batch;
                    break;
                }
                string form = AIMaintenanceRules.ReinforceForm(item == ObjectID.None ? null : item.ToString(), slot);
                if (form != null) return form;
                if (!AIInventory.Can(world, player, slot, SlotAct.Own) || !AIInventory.Read(world, player, slot, out var selected) || selected.objectID != item)
                    return "지정한 현재 장비 슬롯/품목이 일치하지 않음";
                bool elig = TryCheckRepairSlot(world, player, slot, mode, out _, out _, out int max, out bool rf, out bool full);
                if (rf) return "지정한 강화 슬롯의 장비·게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
                if (full) return AIMaintenanceRules.ReinforcedFull(selected.amount, max);
                if (!elig) return "지정한 슬롯의 장비는 강화 대상이 아님";
                break;
            }
            case "repair":
            {
                if (slots != null)
                {
                    string batch = CheckBatchSlots(world, player, slots, mode);
                    if (batch != null) return batch;
                }
                else if (all)
                {
                    var ranks = CollectRepairRanks(world, player, out bool anyReadFailed);
                    string itemFilter = item != ObjectID.None ? item.ToString() : "";
                    var ordered = AIMaintenanceScript.PickRepairOrder(ranks, itemFilter, explicitTarget: false);
                    if (ordered.Count == 0)
                    {
                        if (anyReadFailed) return "수리 대상 장비의 게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
                        return AIMaintenanceRules.NoAutoRepairTargetWords;
                    }
                }
                else if (slot >= 0)
                {
                    if (!AIInventory.Can(world, player, slot, SlotAct.Own) || !AIInventory.Read(world, player, slot, out var selected) || selected.objectID == ObjectID.None || item != ObjectID.None && selected.objectID != item)
                        return "지정한 현재 장비 슬롯/품목이 일치하지 않음";
                    bool elig = TryCheckRepairSlot(world, player, slot, mode, out _, out _, out _, out bool rf, out bool full);
                    if (rf) return "지정한 수리 슬롯의 장비·게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
                    if (full) return "지정한 장비가 이미 최대 내구도임";
                    if (!elig) return "지정한 슬롯의 장비는 수리 대상이 아님";
                }
                else if (item != ObjectID.None)
                {
                    bool found = false;
                    foreach (var source in AIInventory.SlotsFor(world, player, SlotAct.Own))
                        if (AIInventory.Read(world, player, source.slot, out var selected) && selected.objectID == item) { found = true; break; }
                    if (!found) return "지정한 장비 품목이 main/활성 장비 슬롯에 없음";
                    var ranks = CollectRepairRanks(world, player, out bool anyReadFailed);
                    var ordered = AIMaintenanceScript.PickRepairOrder(ranks, item.ToString(), explicitTarget: true);
                    if (ordered.Count == 0)
                    {
                        if (anyReadFailed) return "수리 대상 장비의 게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
                        return "지정한 장비가 모두 이미 최대 내구도이거나 수리 대상이 아님";
                    }
                }
                else
                {
                    var ranks = CollectRepairRanks(world, player, out bool anyReadFailed);
                    var ordered = AIMaintenanceScript.PickRepairOrder(ranks, "", explicitTarget: false);
                    if (ordered.Count == 0)
                    {
                        if (anyReadFailed) return "수리 대상 장비의 게임 DB를 읽지 못함 — 잠시 뒤 다시 시도";
                        return AIMaintenanceRules.NoAutoRepairTargetWords;
                    }
                }
                break;
            }
        }
        if (!string.IsNullOrEmpty(where) && where.IndexOf('@') < 0)
        {
            // 가방상자 실기결함 2: the kind alone — taken when exactly one such station is known (the tile is filled at the choice)
            AIMaintenanceRules.ResolveWhere(where, Facility(mode).ToString(), KnownWheres(world, player, mode), out string bareWhy);
            return bareWhy == null ? null : AIStepRefusal.ItemWords(bareWhy, Facility(mode).ToString());
        }
        if (!string.IsNullOrEmpty(where))
        {
            string facility = Facility(mode).ToString();
            string prefix = "station:" + facility + "@";
            if (!where.StartsWith(prefix, StringComparison.Ordinal)) return AIStepRefusal.ItemWords("정비 작업과 지정 시설의 종류가 다름", facility);
            bool known = KnownStationsFor(world, player, mode).Exists(x => x.where == where);
            if (!known) return AIStepRefusal.ItemWords("지정 정비 시설은 현재 관측/기존 기억에 없음", facility);
        }
        return null;
    }
    // Returns known maintenance stations for mode: in-view, then personal memory (excluding base-gone), then base-area board stations.
    internal static List<(string where, ObjectID id, int2 tile, Entity visibleEntity, bool inView, long seenUnix)> KnownStationsFor(World world, Entity player, string mode)
    {
        var list = new List<(string where, ObjectID id, int2 tile, Entity visibleEntity, bool inView, long seenUnix)>();
        ObjectID facility = Facility(mode);
        if (facility == ObjectID.None) return list;
        var seen = new HashSet<int2>();
        float3 pos = AIBody.Pos(world, player);
        var visible = Stations(world, player, mode);
        visible.Sort((a, b) => math.distancesq(pos.xz, (float2)a.tile).CompareTo(math.distancesq(pos.xz, (float2)b.tile)));
        long now = NowUnix();
        foreach (var x in visible)
        {
            if (!seen.Add(x.tile)) continue;
            list.Add((Where(x.id, x.tile), x.id, x.tile, x.entity, true, now));
        }
        foreach (var memory in AIMemory.RememberedStations(pos))
        {
            if (memory.id != facility) continue;
            string key = Where(memory.id, memory.tile);
            if (AIShare.IsBaseGone(key, memory.seenUnix)) continue;
            if (!seen.Add(memory.tile)) continue;
            list.Add((key, memory.id, memory.tile, Entity.Null, false, memory.seenUnix));
        }
        var board = new List<BoardStation>();
        foreach (var b in AIShare.StationsOfKind(facility.ToString()))
            if (b != null && AIBaseStockReader.BaseOf(b.X, b.Y) != null) board.Add(b);
        board.Sort((a, b) => math.distancesq(pos.xz, new float2(a.X, a.Y)).CompareTo(math.distancesq(pos.xz, new float2(b.X, b.Y))));
        foreach (var b in board)
        {
            var tile = new int2(b.X, b.Y);
            if (!seen.Add(tile)) continue;
            if (AIVision.CanSee(pos, tile) && FindAt(world, facility, tile, includeDisabled: true) == Entity.Null) continue;
            list.Add((Where(facility, tile), facility, tile, Entity.Null, false, b.SeenMs / 1000));
        }
        return list;
    }

    private static List<string> KnownWheres(World world, Entity player, string mode)
    {
        var list = new List<string>();
        foreach (var x in KnownStationsFor(world, player, mode)) list.Add(x.where);
        return list;
    }
    // 검수 1 M1: the where a new maintenance goal keeps (AIGoals.SetGoal) — a kind-only where becomes the one known station
    public static string GoalWhere(World world, Entity player, string mode, string where)
    {
        if (!AIMaintenanceRules.BareStation(where)) return where;
        // 검수 2 n1: a recover goal takes the item back from this player's own upgrade slot (D5) — its where is the pending's
        // forge, never another one that happens to be the only one known now (that blocked the recovery's where check)
        if (mode == "recover")
        {
            var st = Sync(world, player); ObservePending(world, player, st);
            return st.Pending?.PutConfirmed == true && AIMaintenanceRules.WhereMatches(where, st.Pending.Request.Where) ? st.Pending.Request.Where : where;
        }
        try { return AIMaintenanceRules.GoalWhere(where, Facility(mode).ToString(), KnownWheres(world, player, mode)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: goal where failed", e); return where; }
    }
    public static AICandidate ExactCandidate(World world, Entity player, AIObservation observation, string currentKey, LifeSelection selection)
    {
        var s = Sync(world, player); ObservePending(world, player, s);
        if (selection == null || !AIMaintenanceRules.Mode(selection.Mode)) return null;
        if (selection.Mode == "salvage") { var cand = SalvageCandidate(world, player, observation, selection, s); if (cand != null) s.LastShortage = null; return cand; }
        string salvaging = SalvageInFlight(world, player, s); if (salvaging != null) { s.LastResult = salvaging; return null; }
        if (s.Pending != null)
        {
            if (selection.Mode == "recover" || selection.Mode == "upgrade" && s.Pending.Upgraded && SameOriginalGoal(s.Pending)) { var rec = Recovery(world, player, selection, s); if (rec != null) s.LastShortage = null; return rec; }
            if (!AIMaintenanceRules.InPlace(selection.Mode)) { s.LastResult = PendingText(s.Pending) + "; 새 장비 투입은 기존 요청 확인·명시 회수 후 선택(투입 없는 일반 수리·강화는 가능)"; return null; }
            string blocked = RepairBlockedBy(world, player, s); if (blocked != null) { s.LastResult = blocked; return null; }
        }
        if (s.Repair != null && selection.Mode != "recover") { s.LastResult = PendingText(s.Repair) + $"; 게시한 {AIMaintenanceRules.ModeWord(s.Repair.Request.Mode)} 요청 처리 확인 전 새 정비 없음"; return null; }
        if (selection.Mode == "recover") return null;
        // 가방상자 실기결함 2: the reasons a direct choice is not made are said (the input's maintenance line had none)
        if (selection.Slot < 0) { s.LastResult = "정비할 장비 칸이 정해지지 않음"; return null; }
        string where = AIMaintenanceRules.ResolveWhere(selection.Where, Facility(selection.Mode).ToString(), KnownWheres(world, player, selection.Mode), out string whereWhy);
        if (where == null) { s.LastResult = whereWhy; return null; }
        if (!Eligible(world, player, selection.Slot, selection.Mode, out var item, out bool gear)) { s.LastResult = "정확한 현재 main/활성 장비 슬롯의 대상/정비 규칙이 없음"; return null; }
        // 가방상자 실기결함 2: the goal's item (fixed when the goal was set, AIGoals.SetGoal) is the slot's item, or no choice
        string changed = AIMaintenanceRules.SlotItemChanged(selection.Item, item.objectID.ToString(), selection.Slot);
        if (changed != null) { s.LastResult = changed; return null; }
        var chosen = selection.Copy(); chosen.Item = item.objectID.ToString(); chosen.Where = where; chosen = AILife.Resolve(chosen);
        if (AILife.RequestSatisfied(chosen)) { s.LastResult = "현재 정비 요청량1의 실제 결과가 이미 확인됨"; return null; }
        if (observation == null) observation = AIObservation.Take(world, player, false);
        var hit = KnownStationsFor(world, player, chosen.Mode).Find(x => AIMaintenanceRules.WhereMatches(chosen.Where, x.where));
        if (hit.where == null) { s.LastResult = "선택 시설의 현재 모습 또는 기존 기억 없음"; return null; }
        if (chosen.Where != hit.where) { chosen.Where = hit.where; chosen = AILife.Resolve(chosen); }
        if (!hit.inView)
        {
            if (AIVision.CanSee(observation.pos, hit.tile)) { s.LastResult = "선택 시설의 현재 모습 또는 기존 기억 없음"; return null; }
            var memory = new AIMemory.Station { id = hit.id, tile = hit.tile, seenUnix = hit.seenUnix };
            var route = AIApproach.FirstCached(world, player, AICraft.StandTilesFor(world, player, memory), out int2 stand, out string routeWhy);
            if (route == null) { s.LastResult = $"{chosen.Where}로 가는 길 없음({routeWhy})"; return null; }
            s.LastShortage = null;
            return MakeStationWalkCandidate(stand, chosen, progress: false);
        }
        Entity atEntity = hit.visibleEntity;
        if (!Station(world, player, atEntity, Facility(chosen.Mode), out var tile, out int input, out string why)) { s.LastResult = why; return null; }
        var request = new MaintenanceRequest { Mode = chosen.Mode, Selection = chosen.Copy(), World = world, Owner = AIAgent.Cur.Id, Player = player, SourceSlot = chosen.Slot, SourceGear = gear, BeforeItem = item, Station = atEntity, Tile = tile, Where = chosen.Where, InputSlot = input };
        if (!ReadUsableCosts(world, player, atEntity, chosen.Mode, item, request, out why)) { s.LastResult = why; return null; }
        if (AIMaintenanceRules.InPlace(chosen.Mode) && chosen.MatchesGoal) NoteGoalCost(s, request);   // tidy keeps it in the bag (RepairKeep)
        why = Missing(request);
        ChestBlock scrapBlock = null;
        if (why != null && AIMaintenanceRules.InPlace(chosen.Mode))
        {
            // the shortfall is taken from a shared chest farther than the station draws from (the take is the request's own way, not a separate
            // goal: no goal on the row; the request is chosen again once the bag has it)
            var fetch = MaterialFetch(world, player, observation, currentKey, request, chosen, tile, out string words, out scrapBlock);
            if (fetch != null) { fetch.progress = chosen.MatchesGoal; RecordShortage(s, $"{chosen.Where} 장비 {AIInventory.Text(item)}: 실제 비용 {CostsText(request)}; {why} — {words}", null); return fetch; }
        }
        // others' share in the bag is marked to be deposited when the request would spend it, or when it leaves the errand no bag slot
        var deposit = why == null || scrapBlock?.Kind == StepWhy.BagNoRoom ? DepositFirstFact(request, chosen.Mode, out _) : null;
        if (why != null)
        {
            ReportMissing(s, request, chosen, why, scrapBlock);
            return null;
        }
        if (deposit.HasValue) { s.LastResult = deposit.Value.Text; return null; }
        if (chosen.Mode == "upgrade")
        {
            if (!AIInventory.Read(world, player, input, out request.BeforeInput) || request.BeforeInput.objectID != ObjectID.None) { s.LastResult = AIMaintenanceRules.UpgradeSlotUnclear; return null; }
            if (AIInventory.Destination(world, player, item, true, out int room) < 0 || room < 1) { s.LastResult = "업그레이드 전 main 가방 회수 공간 없음"; return null; }
            if (!AIInventory.CanRemove(world, player, chosen.Slot)) { s.LastResult = "선택 장비 출발 슬롯 꺼내기 제한"; return null; }
            why = AIInventory.CapacityAfterRemoval(world, player, chosen.Slot); if (why != null) { s.LastResult = why; return null; }
        }
        string stage = AIMaintenanceRules.InPlace(chosen.Mode) ? "max" + request.ExpectedAmount : $"level{request.BeforeLevel}>{request.ExpectedLevel}";
        string stageShape = AIMaintenanceRules.InPlace(chosen.Mode) ? "max#" : "level#>#";
        request.Key = $"maintain:{chosen.Mode}:{player.Index}.{player.Version}:s{chosen.Slot}:{Identity(item)}:{atEntity.Index}.{atEntity.Version}:i{input}:{stage}:one";
        request.NormalizedKey = $"maintain:{chosen.Mode}:#:s#:{IdentityShape(item)}:#:i#:{stageShape}:one";
        chosen.OfferedCount = 1;
        s.LastShortage = null;
        return new AICandidate { kind = "maintain", key = request.Key, entity = atEntity, tile = tile, itemId = item.objectID, itemVariation = item.variation, itemCount = 1, life = chosen, maintenance = request, progress = chosen.MatchesGoal };
    }
    private static bool SameOriginalGoal(Pending p) => p.Request.Selection?.Goal != null && ReferenceEquals(p.Request.Selection.Goal, AIGoals.Goal) && p.Request.Selection.GoalRevision == AIGoals.GoalRevision;
    private static AICandidate Recovery(World world, Entity player, LifeSelection selection, State s)
    {
        var p = s.Pending;
        if (p == null || !p.PutConfirmed || p.Leftover == null && selection.Slot >= 0 && selection.Slot != p.Request.SourceSlot || !AIMaintenanceRules.WhereMatches(selection.Where, p.Request.Where) || !ItemMatches(selection.Item, p.Request.BeforeItem.objectID)) { s.LastResult = "선택 조건에 맞는 자기 투입 pending 없음"; return null; }
        if (p.Lost != null) { s.LastResult = LostText(p); return null; }
        var chosen = selection.Copy(); chosen.Item = p.Request.BeforeItem.objectID.ToString(); chosen.Slot = p.Request.SourceSlot; chosen.Where = p.Request.Where; chosen.Mode = "recover";
        bool finishes = p.Upgraded && AIMaintenanceRules.RecoveryCompletesUpgrade(p.Upgraded, SameOriginalGoal(p), p.Request.Selection.GoalRevision, AIGoals.GoalRevision);
        if (finishes) chosen = p.Request.Selection.Copy();
        chosen = AILife.Resolve(chosen); chosen.OfferedCount = 1;
        if (AILife.RequestSatisfied(chosen)) return null;
        // D5: the pending item is in this player's own upgrade slot — taken back where the AI stands, no forge walk
        string why;
        if (AIInventory.UpgradeSlot(world, player) != p.Request.InputSlot) { s.LastResult = "자기 업그레이드 칸 위치가 바뀜"; return null; }
        if (!p.TakeConfirmed && (why = QueueReady(world, player, p, true)) != null) { s.LastResult = why; return null; }
        var request = new MaintenanceRequest { Mode = "recover", Selection = chosen.Copy(), World = world, Owner = AIAgent.Cur.Id, Player = player, SourceSlot = p.Request.SourceSlot, SourceGear = p.Request.SourceGear, BeforeItem = p.Request.BeforeItem, BeforeInput = p.Current, Station = p.Request.Station, Tile = p.Leftover == null ? p.Request.Tile : AIBody.TileOf(AIBody.Pos(world, player)), Where = p.Request.Where, InputSlot = p.Request.InputSlot, BeforeLevel = p.Request.BeforeLevel, ExpectedLevel = p.Request.ExpectedLevel, PendingRun = p.Run };
        request.Key = $"maintain:recover:{player.Index}.{player.Version}:p{p.Run}:{Identity(p.Current)}:{request.Station.Index}.{request.Station.Version}:i{request.InputSlot}:level{request.BeforeLevel}>{request.ExpectedLevel}:one";
        request.NormalizedKey = $"maintain:recover:#:p#:{IdentityShape(p.Current)}:#:i#:level#>#:one";
        return new AICandidate { kind = "maintain", key = request.Key, entity = request.Station, tile = request.Tile, itemId = p.Current.objectID, itemVariation = p.Current.variation, itemCount = 1, life = chosen, maintenance = request, progress = chosen.MatchesGoal };
    }
    [ThreadStatic] internal static string LastFailShape;
    public static string Stale(World world, Entity player, AICandidate candidate) => candidate.maintenance == null ? "정비 요청 payload 없음" : Stale(world, player, candidate.maintenance);
    internal static string StaleRequest(World world, Entity player, MaintenanceRequest request) => request == null ? "정비 요청 payload 없음" : Stale(world, player, request);
    internal static string Stale(World world, Entity player, MaintenanceRequest request)
    {
        LastFailShape = null;
        if (request == null || request.Player != player || request.Owner != AIAgent.Cur.Id || !ReferenceEquals(request.World, world)) return "정비 요청 월드/캐릭터/플레이어 신원 변경";
        var f = StaleFact(world, player, request);
        if (!f.HasValue) return null;
        LastFailShape = f.Value.Shape;
        return f.Value.Text;
    }
    internal static FailureReasonFact? StaleFact(World world, Entity player, MaintenanceRequest request)
    {
        if (request == null || request.Player != player || request.Owner != AIAgent.Cur.Id || !ReferenceEquals(request.World, world)) return FailureReasonFact.Fixed("정비 요청 월드/캐릭터/플레이어 신원 변경");
        var s = Sync(world, player); ObservePending(world, player, s);
        if (request.Mode == "salvage_return") { string rs = ReturnStale(world, player, request, s); return rs != null ? FailureReasonFact.Fixed(rs) : (FailureReasonFact?)null; }
        if (!AIMaintenanceRules.Mode(request.Mode)) return FailureReasonFact.Fixed("정비 mode가 유효하지 않음");
        string common = AILife.ExecuteStale(new AICandidate { life = request.Selection }); if (common != null) return FailureReasonFact.Fixed(common);
        if (AIMaintenanceRules.InPlace(request.Mode) && s.RepairGoal != null && s.RepairGoal.IsBatch && s.RepairGoal.GoalRev == AIGoals.GoalRevision)
        {
            if (!s.RepairGoal.CanRunPin(request.SourceSlot, request.BeforeItem.objectID.ToString(), request.BeforeItem.variation, request.BeforeItem.auxDataIndex))
                return FailureReasonFact.Fixed($"현재 {AIMaintenanceRules.ModeWord(request.Mode)} 큐 핀과 슬롯/장비가 일치하지 않음");
        }
        if (request.Mode == "salvage") { string sw = SalvageStale(world, player, request, s); return sw != null ? FailureReasonFact.Fixed(sw, LastFailShape ?? AIMaintenanceRules.LastRoomShape ?? sw) : (FailureReasonFact?)null; }
        string salvaging = SalvageInFlight(world, player, s); if (salvaging != null) return FailureReasonFact.Fixed(salvaging);
        if (request.Mode == "recover")
        {
            if (s.Pending == null || s.Pending.Run != request.PendingRun || !s.Pending.PutConfirmed) return FailureReasonFact.Fixed("정확한 자기 pending이 바뀜");
            if (AIInventory.UpgradeSlot(world, player) != request.InputSlot) return FailureReasonFact.Fixed("자기 업그레이드 칸 위치 변경");   // D5: own slot, no forge needed
            string qr = s.Pending.TakeConfirmed ? null : QueueReady(world, player, s.Pending, true);
            return qr != null ? FailureReasonFact.Fixed(qr) : (FailureReasonFact?)null;
        }
        if (s.Repair != null) return FailureReasonFact.Fixed($"기존 자기 {AIMaintenanceRules.ModeWord(s.Repair.Request.Mode)} 요청의 처리가 남아 있음");
        if (AIMaintenanceRules.InPlace(request.Mode)) { string blocked = RepairBlockedBy(world, player, s); if (blocked != null) return FailureReasonFact.Fixed(blocked); }
        else if (s.Pending != null) return FailureReasonFact.Fixed("기존 자기 정비 요청/투입물의 처리가 남아 있음");
        if (!AIInventory.Can(world, player, request.SourceSlot, SlotAct.Own) || AIInventory.IsCarried(world, player, request.SourceSlot) == request.SourceGear || !AIInventory.Read(world, player, request.SourceSlot, out var item) || !item.EqualsExact(request.BeforeItem)) return FailureReasonFact.Fixed("선택 장비의 슬롯/활성 프리셋/variation/aux/상태가 바뀜");
        if (!Station(world, player, request.Station, Facility(request.Mode), out var t, out int at, out string reason) || math.any(t != request.Tile) || at != request.InputSlot) return FailureReasonFact.Fixed(reason ?? "선택 정비 시설 위치/입력 변경");
        string gate = AIInventory.Gate(world, player); if (gate != null) return FailureReasonFact.Fixed(gate);
        var costs = new MaintenanceRequest();
        if (!ReadUsableCosts(world, player, request.Station, request.Mode, item, costs, out reason)) return FailureReasonFact.Fixed(reason);
        if (!CostsEqual(request, costs)) return FailureReasonFact.Fixed("선택 뒤 실제 정비 비용/효과가 바뀜");
        var missing = MissingFact(costs) ?? DepositFirstFact(costs, request.Mode, out _); if (missing.HasValue) return missing;
        if (request.Mode == "upgrade")
        {
            if (!AIInventory.Read(world, player, request.InputSlot, out var input) || !input.EqualsExact(request.BeforeInput) || input.objectID != ObjectID.None) return FailureReasonFact.Fixed("자기 업그레이드 칸이 바뀜; 기존 물품을 대체하지 않음");
            if (AIInventory.Destination(world, player, item, true, out int room) < 0 || room < 1) return FailureReasonFact.Fixed("main 회수 공간이 사라짐");
            if (!AIInventory.CanRemove(world, player, request.SourceSlot)) return FailureReasonFact.Fixed("출발 슬롯 꺼내기 제한");
            return AIInventory.CapacityAfterRemovalFact(world, player, request.SourceSlot);
        }
        return null;
    }
    public static AISkill Make(AICandidate candidate)
    {
        AISkill s = candidate.maintenance?.Mode == "salvage"
            ? (AISkill)new SalvageSkill(candidate.maintenance)
            : candidate.maintenance?.Mode == "salvage_return" ? (AISkill)new SalvageReturnSkill(candidate.maintenance)
            : new MaintenanceSkill(candidate.maintenance);
        if (!string.IsNullOrEmpty(candidate.key))
        {
            string norm = candidate.maintenance?.NormalizedKey;
            s.SetWorkKey(candidate.key, !string.IsNullOrEmpty(norm) ? FailureWorkKeyFact.Named(candidate.key, norm) : FailureWorkKeyFact.Plain(candidate.key));
        }
        return s;
    }
    private static string PendingText(Pending p) => AIReportGear.RenderPending(SnapshotOf(p, p?.Request?.Mode ?? "upgrade"));
    // 결함 8 검수 권고 1: a record settled under a later goal (the observer, the report's own ObservePending) is the fact of
    // the goal its last request was posted under, not of the goal that runs when it is seen; forGoalNow: the record's goal
    // is the one of now (a salvage request taken over by the same goal set again)
    private static void SettledResult(State s, Pending p, MaintenanceResultFact fact, bool forGoalNow = false, int runId = 0)
    {
        var slotKind = SlotKindOf(s, p);
        if (slotKind == MaintenanceSlotKind.None && p?.Request != null)
            slotKind = AIMaintenanceRules.InPlace(p.Request.Mode) ? MaintenanceSlotKind.Repair : p.Request.Mode == "salvage" || p.Request.Mode == "salvage_return" ? MaintenanceSlotKind.Salvage : MaintenanceSlotKind.Pending;
        RecordOutcome(s, fact, AIMaintenanceRules.RecordResultRev(p.PostedRev, AIGoals.GoalRevision, forGoalNow), runId, slotKind);
    }
    // M3 (02-spec §6 blocks a new item input only): a repair puts nothing into a forge. It waits only while the forge
    // pending's own posted request is unprocessed, so two requests are never in flight at once.
    private static string RepairBlockedBy(World world, Entity player, State s)
    {
        var p = s.Pending;
        if (p == null || !p.Posted || QueueReady(world, player, p, false) == null) return null;
        return PendingText(p) + "; 자기 업그레이드/회수 요청 처리 확인 뒤 일반 수리·강화 가능";
    }
    // ------------------------------------------------------------------ M2: a pending that cannot be recovered
    private static MaintenanceLostFact CaptureLost(Pending p, bool auto)
        => new MaintenanceLostFact(
            auto,
            p?.Request?.Mode ?? "upgrade",
            p?.Request != null ? p.Request.SourceSlot : -1,
            p != null ? ItemFactOf(p.Current) : MaintenanceItemFact.Empty,
            p?.Request?.Where ?? "",
            p?.Lost ?? "",
            p?.Run ?? 0,
            p?.PutConfirmed == true,
            p?.Upgraded == true);
    private static string LostText(Pending p) => AIMaintenanceFacts.RenderLostFact(CaptureLost(p, auto: false));
    private static void ObserveLoss(World world, Entity player, Pending p)
    {
        p.LostFresh = false;
        if (!p.PutConfirmed || p.TakeConfirmed || p.Posted && QueueReady(world, player, p, false) != null) { p.Lost = null; return; }
        if (AIInventory.UpgradeSlot(world, player) != p.Request.InputSlot) return;
        if (!AIInventory.Read(world, player, p.Request.InputSlot, out var item)) return;
        bool same = SameObject(item, p.Request.BeforeItem);
        bool postedTake = !same && p.PostedKind == "take";
        bool heldNow = postedTake && HeldCount(world, player, p.Current) > p.HeldBeforeTake;
        int step = AIMaintenanceRules.StepPendingLoss(
            true, true, true, same, postedTake, p.TakeArrivedSeen, heldNow, item.objectID == ObjectID.None,
            same ? "" : AIInventory.Text(p.Current), same ? "" : AIInventory.Text(item),
            ref p.Lost, ref p.LostFresh, out string ownTakeDone);
        if (step == AIMaintenanceRules.PendingLossTakeDone) p.OwnTakeDone = ownTakeDone;
    }
    // Counts exact item matches across the player's inventory buffer excluding the player's upgrade slot.
    private static int HeldCount(World world, Entity player, ContainedObjectsBuffer item)
    {
        var em = world.EntityManager; if (item.objectID == ObjectID.None || !em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        int upg = AIInventory.UpgradeSlot(world, player);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true); int n = 0;
        for (int i = 0; i < buf.Length; i++)
            if (i != upg && buf[i].objectID == item.objectID && (item.auxDataIndex != 0 ? buf[i].auxDataIndex == item.auxDataIndex : buf[i].variation == item.variation)) n++;
        return n;
    }
    // Automatically clears an unrecoverable upgrade pending record when no maintenance skill is running.
    internal static bool AutoAbandonLost(World world, Entity player, out string fact, out bool blocksCurrentGoal, out string itemId)
    {
        fact = ""; blocksCurrentGoal = false; itemId = "";
        if (!States.TryGetValue(AIAgent.Cur, out var known) || known.Pending == null) return false;
        if (AIBody.Current is MaintenanceSkill running && running.Status == SkillStatus.Running) return false;
        var s = Sync(world, player); ObservePending(world, player, s);
        var p = s.Pending;
        if (p == null || p.Lost == null || !p.LostFresh) return false;
        var lost = CaptureLost(p, auto: true);
        fact = AIMaintenanceFacts.RenderLostFact(lost);
        itemId = p.Current.objectID != ObjectID.None ? p.Current.objectID.ToString() : "";
        var g = AIGoals.Goal;
        blocksCurrentGoal = g != null && g.IsReal && g.kind == GoalKind.Maintenance
            && (g.mode == "recover" || g.mode == "upgrade" && SameOriginalGoal(p));
        s.Pending = null;
        RecordOutcome(s, MaintenanceResultFact.PendingLost(lost, AIGoals.GoalRevision, NowUnix(), 0), AIGoals.GoalRevision, 0, MaintenanceSlotKind.Pending);
        if (!blocksCurrentGoal)
        {
            var ev = EventRecord.ReplanMaintenanceLost(lost);
            AIPlanner.RequestReplan(world, player, ev, false);
        }
        return true;
    }
    public static string StallNote(World world, Entity player) => Report(world, player);
    public static bool GoalDone(World world, Entity player, out MaintenanceGoalDoneFact fact)
    {
        string reportNote = Report(world, player);
        if (AIGoals.Goal.kind != GoalKind.Maintenance)
        {
            fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.NotDone, reportNote: reportNote);
            return false;
        }
        if (AIMaintenanceRules.InPlace(AIGoals.Goal.mode) && States.TryGetValue(AIAgent.Cur, out var rst) && rst.RepairGoal != null && rst.RepairGoal.GoalRev == AIGoals.GoalRevision)
        {
            if (rst.RepairGoal.IsBatch)
            {
                if (!rst.RepairGoal.IsCompleted)
                {
                    fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.NotDone, reportNote: reportNote);
                    return false;
                }
                bool leavesOut = rst.RepairGoal.LeavesOut;
                fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.BatchRepairDone, rst.RepairGoal.DoneItems, rst.RepairGoal.SkippedFull, reportNote, reinforce: leavesOut, notDone: leavesOut ? rst.RepairGoal.NotDoneItems() : null);
                return true;
            }
            if (rst.RepairGoal.IsCompleted)
            {
                fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.SingleRepairDone, null, rst.RepairGoal.SkippedFull, reportNote);
                return true;
            }
            if (rst.RepairGoal.AllSkippedFull)
            {
                fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.RepairAllSkippedFull, null, rst.RepairGoal.SkippedFull, reportNote);
                return false;
            }
            if (rst.RepairGoal.EndedWithSkippedChanged)
            {
                fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.RepairSkippedChanged, rst.RepairGoal.DoneItems, rst.RepairGoal.SkippedFull, reportNote);
                return false;
            }
        }
        if (AIGoals.Goal.mode == "salvage" && States.TryGetValue(AIAgent.Cur, out var sst) && sst.SalvageGoal != null && sst.SalvageGoal.GoalRev == AIGoals.GoalRevision)
        {
            if (!sst.SalvageGoal.IsCompleted)
            {
                fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.NotDone, reportNote: reportNote);
                return false;
            }
            if (sst.SalvageGoal.Left != "") reportNote = (string.IsNullOrEmpty(reportNote) ? "" : reportNote + " / ") + sst.SalvageGoal.Left;
            fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.BatchSalvageDone, sst.SalvageGoal.DoneSlotItems(), null, reportNote, sst.SalvageGoal.TotalScrapGained, doneBefore: sst.SalvageGoal.DoneBefore);
            return true;
        }
        var selected = AILife.ForGoal(AIGoals.Goal);
        if (AILife.RequestSatisfied(selected))
        {
            fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.ExplicitRequestDone, reportNote: reportNote);
            return true;
        }
        // Salvage: a change observed after the request's skill already ended still completes the goal.
        if (States.TryGetValue(AIAgent.Cur, out var st) && EndedFor(st, AIGoals.Goal)?.Stage == 1)
        {
            fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.SalvageObservedAfterSkill, reportNote: reportNote);
            return true;
        }
        fact = new MaintenanceGoalDoneFact(MaintenanceDoneKind.NotDone, reportNote: reportNote);
        return false;
    }
    private static bool SameChange(InventoryChangeData a, InventoryChangeData b) => a.inventoryAction == b.inventoryAction && a.inventory1 == b.inventory1 && a.entityOrInventory2 == b.entityOrInventory2 && a.index1 == b.index1 && a.index2 == b.index2;
    private static bool SameCraft(CraftActionData a, CraftActionData b) => a.craftAction == b.craftAction && a.targetInventoryEntity == b.targetInventoryEntity && a.int0 == b.int0 && a.craftingEntity == b.craftingEntity;
    private static string QueueReady(World world, Entity player, Pending p, bool exactInput)
    {
        if (!p.Posted) return exactInput && !ObserveExactInput(world, p) ? "정확한 자기 pending 입력을 현재 확인하지 못함" : null;
        var em = world.EntityManager;
        try
        {
            em.CompleteDependencyBeforeRO<UIActionsCD>();
            if (!em.HasComponent<UIActionsCD>(player)) return "요청 처리 미확인; UIActionsCD 없음, 회수 대기";
            NetworkTick current;
            using (var time = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
            { if (time.CalculateEntityCount() != 1) return "요청 처리 미확인; server tick 없음, 회수 대기"; current = time.GetSingleton<NetworkTime>().ServerTick; }
            var applied = em.GetComponentData<UIActionsCD>(player).lastActionTick;
            bool pending = false, read = false;
            if (p.PostedKind == "craft")
            {
                em.CompleteDependencyBeforeRO<CraftBuffer>();
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CraftBuffer>()))
                using (var entities = q.ToEntityArray(Allocator.Temp))
                    foreach (var entity in entities) { read = true; foreach (var entry in em.GetBuffer<CraftBuffer>(entity, true)) if (entry.playerEntity == player && SameCraft(entry.craftActionData, p.Craft)) pending = true; }
            }
            else
            {
                em.CompleteDependencyBeforeRO<InventoryChangeBuffer>();
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryChangeBuffer>()))
                using (var entities = q.ToEntityArray(Allocator.Temp))
                    foreach (var entity in entities) { read = true; foreach (var entry in em.GetBuffer<InventoryChangeBuffer>(entity, true)) if (entry.playerEntity == player && SameChange(entry.inventoryChangeData, p.Change)) pending = true; }
            }
            bool input = !exactInput || ObserveExactInput(world, p);
            if (!read) return "요청 처리 미확인; 소비 버퍼를 읽을 수 없음, 회수 대기";
            return AIMaintenanceRules.RecoveryReady(current.IsValid && current.IsNewerThan(p.PostedTick), applied.IsValid && !p.PostedTick.IsNewerThan(applied), pending, input);
        }
        catch (Exception e) { return "요청 처리 미확인; " + e.GetType().Name + ", 회수 대기"; }
    }
    // D5: the pending item sits in the player's own upgrade slot, seen without the forge in view
    private static bool ObserveExactInput(World world, Pending p) => p.PutConfirmed
        && AIInventory.UpgradeSlot(world, p.Request.Player) == p.Request.InputSlot
        && AIInventory.Read(world, p.Request.Player, p.Request.InputSlot, out var current) && current.EqualsExact(p.Current);
    private static void ObservePending(World world, Entity player, State s)
    {
        ObserveSalvage(world, player, s);
        var r = s.Repair;
        if (r != null && r.Posted && QueueReady(world, player, r, false) == null)
        {
            // A repair targets this player's own slot. Once processing is proven, no station inventory is read.
            bool stationVisible = Station(world, player, r.Request.Station, ObjectID.SalvageAndRepairStation, out _, out _, out string stationWhy);
            ConfirmRepair(world, player, r.Request, new PendingHandle(r), out var repairOutcome, lateObserver: true, stationMissingWhy: stationVisible ? "" : stationWhy);
            SettledResult(s, r, repairOutcome);
            // The original skill records its own ILifeResult, if still running. Observation never records a second run.
            s.Repair = null;
        }
        ObserveLeftover(world, player, s);
        var p = s.Pending; if (p == null) return;
        if (p.Leftover == null) RebindForge(world, p);
        if (p.Posted && p.PostedKind == "take" && !p.TakeArrivedSeen && HeldCount(world, player, p.Current) > p.HeldBeforeTake) p.TakeArrivedSeen = true;   // review-3 R2
        ObserveUpgrade(world, player, p);
        ObserveLoss(world, player, p);
        // A running recovery of this pending settles its own receipt; otherwise the observed own take ends it here.
        if (p.OwnTakeDone != null && !(AIBody.Current is MaintenanceSkill running && running.Status == SkillStatus.Running && running.PendingRun == p.Run))
        {
            s.Pending = null;
            SettledResult(s, p, MaintenanceResultFact.UpgradeOwnTakeOutcome(p.OwnTakeDone, p.Upgraded, p.Request.BeforeLevel, p.Current.variation));
        }
    }
    // Gear in the own upgrade slot that no request of this session put there (the upgrade was cut off by a reconnect): its record is made
    // from the slot and follows it until a take is posted, so recover takes it out like any pending item.
    private static void ObserveLeftover(World world, Entity player, State s)
    {
        var p = s.Pending; if (p != null && (p.Leftover == null || p.Posted)) return;
        int slot = AIInventory.UpgradeSlot(world, player); ContainedObjectsBuffer item = default;
        bool read = slot >= 0 && AIInventory.Read(world, player, slot, out item);
        int step = AIMaintenanceRules.LeftoverStep(read, read && AIInventory.Info(item)?.isStackable == false, p != null && p.Request.InputSlot == slot && item.EqualsExact(p.Current));
        if (step == AIMaintenanceRules.LeftoverKeep) return;
        s.Pending = step == AIMaintenanceRules.LeftoverNone ? null : Pending.InSlot(++s.NextRun,
            new MaintenanceRequest { Mode = "recover", Where = "", World = world, Owner = AIAgent.Cur.Id, Player = player, BeforeItem = item, InputSlot = slot },
            AIMaintenanceFacts.LeftoverName(item.objectID.ToString(), AIExperience.ItemLevel(item.objectData)));
    }
    // The server unloads a chunk with no player near it and makes a new entity when it loads again
    // (UnloadToSerializeWorldSystem), so the pending's forge is found again by its tile and kind before anything reads it.
    private static bool AtTile(EntityManager em, Entity e, ObjectID id, int2 tile) => e != Entity.Null && em.Exists(e)
        && !(em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e))
        && em.HasComponent<ObjectDataCD>(e)
        && em.GetComponentData<ObjectDataCD>(e).objectID == id && em.HasComponent<LocalTransform>(e) && math.all(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position) == tile);
    private static Entity FindAt(World world, ObjectID id, int2 tile, bool includeDisabled = false)
    {
        foreach (var (e, pos) in FindStations(world, id, includeDisabled))
            if (math.all(AIBody.TileOf(pos) == tile)) return e;
        return Entity.Null;
    }
    // Rebinds an UpgradeForge entity after chunk reload; updates only Station and move chest references (player owns fromEntity/toEntity).
    private static void RebindForge(World world, Pending p)
    {
        var em = world.EntityManager; var old = p.Request.Station;
        if (AtTile(em, old, ObjectID.UpgradeForge, p.Request.Tile)) return;
        var found = FindAt(world, ObjectID.UpgradeForge, p.Request.Tile); if (found == Entity.Null) return;
        p.Request.Station = found;
        if (p.PutMove != null && p.PutMove.chest == old) p.PutMove.chest = found;
        if (p.TakeMove != null && p.TakeMove.chest == old) p.TakeMove.chest = found;
        SetSlotObservation(p, $"대장간 엔티티가 다시 만들어짐(청크 재로드로 보임); 같은 자리 {p.Request.Where}의 대장간에 다시 연결");
    }
    private static void ObserveUpgrade(World world, Entity player, Pending p)
    {
        if (AIInventory.UpgradeSlot(world, player) != p.Request.InputSlot)
        { SetSlotObservation(p, "자기 업그레이드 칸 위치가 바뀜; 마지막 pending 관측만 보존"); return; }
        if (!p.PutConfirmed && p.PutMove != null && p.Posted && p.PostedKind == "put" && QueueReady(world, player, p, false) == null && p.PutMove.ObservedAmount(world, pendingMaintenance: true) == 1)
        { p.ConfirmForgePut(world); SetSlotObservation(p, "정상 투입의 출발 감소/자기 업그레이드 칸 증가1 확인"); }
        if (!p.PutConfirmed) return;
        if (p.PostedKind == "craft" && AIInventory.Read(world, p.Request.Player, p.Request.InputSlot, out var item) && SameObject(item, p.Request.BeforeItem))
        {
            if (p.Upgraded)
            {
                if (!item.EqualsExact(p.Current)) SetSlotObservation(p, "이미 확인한 업그레이드 물품의 정확 variation/내구도/상태 stamp가 바뀜; pending 재채택/회수 차단");
            }
            else if (item.variation == p.Request.ExpectedLevel)
            {
                p.Current = item; p.Upgraded = true;
                p.MaterialDeltas = ReadMaterialDeltas(world, player, p);
                if (p.DrewNear) AIBase.NoteButtonChests(world, player, p.Request.Station);
                SetSlotObservation(p, $"레벨 {p.Request.BeforeLevel}→{item.variation} 변화 확인, 가방 미회수. {AIMaintenanceFacts.RenderMaterialChanges(p.MaterialDeltas, p.RepairBeforeLevel)}");
            }
            else if (item.variation == p.Request.BeforeItem.variation) p.Current = item;
            else SetSlotObservation(p, "예상과 다른 레벨 변화; 임의 재업그레이드/회수 대상 대체 없음");
        }
        if (!p.TakeConfirmed && p.TakeMove != null && p.PostedKind == "take" && QueueReady(world, player, p, false) == null && p.TakeMove.ObservedAmount(world, pendingMaintenance: true) == 1
            && p.ConfirmForgeTake(world, p.TakeMove))
            SetSlotObservation(p, "자기 pending 출발 감소와 main 가방 정확 snapshot 수령1 확인");
    }
    public static string StaleMove(World world, Entity player, AIInventoryMove move)
    {
        var s = Sync(world, player); var p = s.Pending;
        if (move.maintenance == null || p == null || move.maintenance.PendingRun != p.Run || move.chest != p.Request.Station) return "정비 이동의 자기 pending/시설 binding 불일치";
        if (move.mode == AIInventoryMove.ForgePut)
        {
            if (!Station(world, player, move.chest, ObjectID.UpgradeForge, out var tile, out int input, out string why) || math.any(tile != p.Request.Tile) || input != p.Request.InputSlot) return why ?? "대장간 위치/업그레이드 칸 변경";
            if (!ReferenceEquals(move, p.PutMove) || p.PutConfirmed) return "새 물품 투입을 허용할 pending 상태가 아님";
            if (!AIInventory.Can(world, player, move.from, SlotAct.Own) || AIInventory.IsCarried(world, player, move.from) == p.Request.SourceGear) return "투입 장비의 활성 프리셋/슬롯 변경";
            return null;
        }
        if (!p.PutConfirmed || !ReferenceEquals(move, p.TakeMove) || p.TakeConfirmed) return "회수할 정확 자기 pending 상태가 아님";
        if (AIInventory.UpgradeSlot(world, player) != p.Request.InputSlot) return "자기 업그레이드 칸 위치 변경";   // D5: own slot, no forge needed
        return QueueReady(world, player, p, true);
    }
    public static string SlotBarrier(World world, Entity player, AIInventoryMove move)
    {
        var s = Sync(world, player);
        return Barrier(world, player, s.Pending, move) ?? Barrier(world, player, s.Repair, move) ?? SalvageBarrier(world, player, s.Salvage, move);
    }
    private static string Barrier(World world, Entity player, Pending p, AIInventoryMove move)
    {
        if (p == null || !p.Posted) return null;
        if (ReferenceEquals(move, p.PutMove) || ReferenceEquals(move, p.TakeMove)) return null;
        if (QueueReady(world, player, p, false) == null) return null;
        bool source = move.fromEntity == player && move.from == p.Request.SourceSlot || move.toEntity == player && move.to == p.Request.SourceSlot;
        bool forge = p.Request.InputSlot >= 0 && (move.fromEntity == player && move.from == p.Request.InputSlot || move.toEntity == player && move.to == p.Request.InputSlot);   // D5: own upgrade slot
        bool transfer = p.PostedKind != "craft" && (Touches(move, p.Change.inventory1, p.Change.index1) || Touches(move, p.Change.entityOrInventory2, p.Change.index2));
        return source || forge || transfer ? "자기 정비 요청 처리 미확인; 해당 정확 슬롯 교환/이동 대기" : null;
    }
    private static bool Touches(AIInventoryMove move, Entity inventory, int slot) => move.fromEntity == inventory && move.from == slot || move.toEntity == inventory && move.to == slot;
    public static void MovePosted(World world, Entity player, AIInventoryMove move, NetworkTick tick, InventoryChangeData data)
    {
        var s = Sync(world, player); var p = s.Pending;
        if (p == null || move.maintenance == null || move.maintenance.PendingRun != p.Run) return;
        p.RecordPost(tick, data, move.mode == AIInventoryMove.ForgePut ? "put" : "take");
        SetSlotObservation(p, "정상 이동 요청 게시; 처리/양쪽 이동 미확인");
        if (p.PostedKind == "take") { p.HeldBeforeTake = HeldCount(world, player, p.Current); p.TakeArrivedSeen = false; }
    }
    public static string MoveReceiptReady(World world, Entity player, AIInventoryMove move)
    {
        var s = Sync(world, player); var p = s.Pending;
        if (p == null || move.maintenance?.PendingRun != p.Run) return "정비 이동 pending이 바뀜";
        if (move.mode == AIInventoryMove.ForgeTake && (!move.beforeFrom.EqualsExact(p.Current)
            || !AIInventory.Read(world, move.toEntity, move.to, out var received) || !move.MatchesEquipmentReceipt(received))) return "회수한 main 물품의 정상 이동 variation/상태 전이 미확인";
        return QueueReady(world, player, p, false);
    }
    public static string MoveObservationReady(World world, Entity player, AIInventoryMove move)
    {
        var p = Sync(world, player).Pending;
        if (p == null || move.maintenance?.PendingRun != p.Run) return "정비 이동의 자기 pending 변경";
        if (move.mode == AIInventoryMove.ForgeTake) return AIInventory.UpgradeSlot(world, player) == p.Request.InputSlot ? null : "자기 업그레이드 칸 위치 변경";   // D5: no forge needed to take back
        if (!Station(world, player, move.chest, ObjectID.UpgradeForge, out var tile, out int input, out string why) || math.any(tile != p.Request.Tile) || input != p.Request.InputSlot) return why ?? "정비 시설 위치/업그레이드 칸 변경";
        return math.distance(AIBody.Pos(world, player).xz, (float2)tile) > AICraft.StationRange ? "정비 물품 이동 중 시설 거리 이탈" : null;
    }
    public static void MoveObserved(World world, Entity player, AIInventoryMove move, int confirmed)
    {
        var s = Sync(world, player); var p = s.Pending;
        if (confirmed != 1 || p == null || move.maintenance?.PendingRun != p.Run) return;
        if (move.mode == AIInventoryMove.ForgePut) p.ConfirmForgePut(world);
        else p.ConfirmForgeTake(world, move);
        SetSlotObservation(p, move.mode == AIInventoryMove.ForgePut ? "양쪽 변화로 자기 투입1 확인" : "양쪽 변화로 자기 pending main 회수1 확인");
    }
    internal static PendingHandle Begin(World world, Entity player, MaintenanceRequest request)
    {
        var s = Sync(world, player);
        if (request.Mode == "recover") return s.Pending == null || s.Pending.Run != request.PendingRun ? null : new PendingHandle(s.Pending);
        if (s.Repair != null || SalvageInFlight(world, player, s) != null) return null;
        if (AIMaintenanceRules.InPlace(request.Mode)) { if (RepairBlockedBy(world, player, s) != null) return null; }
        else if (s.Pending != null) return null;
        var p = new Pending { Run = ++s.NextRun, Request = request, Current = request.BeforeItem };
        request.PendingRun = p.Run;
        if (AIMaintenanceRules.InPlace(request.Mode)) { s.Repair = p; if (s.Pending != null && !s.Pending.Upgraded) s.Pending.RepairBeforeLevel = true; }
        else s.Pending = p;
        return new PendingHandle(p);
    }
    internal sealed class PendingHandle
    {
        internal readonly Pending Value;
        internal PendingHandle(Pending p) { Value = p; }
    }
    internal static AIInventoryMove Put(World world, Entity player, MaintenanceRequest request, PendingHandle handle)
    {
        var p = handle.Value;
        var move = new AIInventoryMove { mode = AIInventoryMove.ForgePut, key = request.Key + ":put", normalizedKey = (request.NormalizedKey ?? request.Key) + ":put", label = "정확 장비 자기 업그레이드 칸 투입1", fromEntity = player, toEntity = player, from = request.SourceSlot, to = request.InputSlot, count = 1, beforeFrom = request.BeforeItem, beforeTo = request.BeforeInput, chest = request.Station, goal = null, maintenance = request };
        p.PutMove = move; return move;
    }
    // null with noRoom: no main bag slot takes the item; null without it: the pending's posted request is not seen processed yet.
    internal static AIInventoryMove Take(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out bool noRoom, out string why)
    {
        noRoom = false;
        var p = handle.Value; why = QueueReady(world, player, p, true); if (why != null) return null;
        int slot = RecoveryDestination(world, player, request.SourceSlot, p.Current, out int room);
        if (slot < 0 || room < 1 || !AIInventory.Read(world, player, slot, out var before)) { noRoom = true; why = RecoveryNoRoomText(p); return null; }
        var move = new AIInventoryMove { mode = AIInventoryMove.ForgeTake, key = request.Key + ":take", normalizedKey = (request.NormalizedKey ?? request.Key) + ":take", label = "자기 업그레이드 칸에서 main 가방 회수1", fromEntity = player, toEntity = player, from = request.InputSlot, to = slot, count = 1, beforeFrom = p.Current, beforeTo = before, chest = request.Station, goal = null, maintenance = request };
        p.TakeMove = move; return move;
    }
    private static int RecoveryDestination(World world, Entity player, int source, ContainedObjectsBuffer item, out int room)
    {
        int first = AIInventory.Destination(world, player, item, true, out room);
        bool sourceMain = source >= 0 && AIInventory.IsMain(world, player, source);
        int slot = AIMaintenanceRules.RecoverySlot(source, sourceMain,
            sourceMain && AIInventory.Read(world, player, source, out var original) && original.objectID == ObjectID.None,
            sourceMain && AIInventory.SlotAllows(world, player, source, item) == null, first);
        if (slot != first) room = 1;
        return slot;
    }
    private static string RecoveryNoRoomText(Pending p) => $"업그레이드 칸의 {p.Current.objectID}을(를) 되찾을 본 가방 빈칸이 없음 — 빈칸을 만든 뒤 다시 recover (장비는 업그레이드 칸에 그대로 있음)";
    // True when the item is still in the upgrade slot, ready to be taken, and no main bag slot takes it.
    private static bool RecoveryNoRoom(World world, Entity player, Pending p, ref StepWhy kind, ref string why, ref List<string> relatedItems)
    {
        if (p.TakeConfirmed || QueueReady(world, player, p, true) != null) return false;
        if (RecoveryDestination(world, player, p.Request.SourceSlot, p.Current, out int room) >= 0 && room > 0) return false;
        kind = StepWhy.BagNoRoom; why = RecoveryNoRoomText(p); relatedItems = new List<string> { p.Current.objectID.ToString() };
        return true;
    }
    internal static bool Post(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out string why)
        => Post(world, player, request, handle, out why, out _);

    internal static bool Post(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out string why, out string whyShape)
    {
        whyShape = null;
        var p = handle.Value;
        if (!Station(world, player, request.Station, Facility(request.Mode), out var tile, out int input, out why) || math.any(tile != request.Tile) || input != request.InputSlot) { why = whyShape = why ?? "정비 시설 위치/입력 변경"; return false; }
        if (math.distance(AIBody.Pos(world, player).xz, (float2)request.Tile) > AICraft.StationRange) { why = whyShape = "정비 요청 직전 시설 거리 이탈"; return false; }
        string gate = AIInventory.Gate(world, player); if (gate != null) { why = whyShape = gate; return false; }
        if (p.Posted && QueueReady(world, player, p, !AIMaintenanceRules.InPlace(request.Mode)) != null) { why = whyShape = "직전 자기 요청 처리 미확인; 새 정비 요청 없음"; return false; }
        var actual = new MaintenanceRequest(); var item = request.BeforeItem;
        if (request.Mode == "upgrade")
        {
            if (!p.PutConfirmed || !ObserveExactInput(world, p)) { why = whyShape = "자기 투입/정확 forge 입력 미확인"; return false; }
            item = p.Current;
        }
        else if (!AIInventory.Can(world, player, request.SourceSlot, SlotAct.Own) || AIInventory.IsCarried(world, player, request.SourceSlot) == request.SourceGear || !AIInventory.Read(world, player, request.SourceSlot, out item) || !item.EqualsExact(request.BeforeItem))
        { why = whyShape = "게시 직전 선택 장비 슬롯/프리셋/정확 상태 변경"; return false; }
        if (!ReadUsableCosts(world, player, request.Station, request.Mode, item, actual, out why) || !CostsEqual(request, actual)) { why = whyShape = why ?? "게시 직전 실제 비용/효과 변경"; return false; }
        var missing = MissingFact(actual) ?? DepositFirstFact(actual, request.Mode, out _); if (missing.HasValue) { why = missing.Value.Text; whyShape = missing.Value.Shape; return false; }
        var data = AIMaintenanceRules.InPlace(request.Mode) ? Create.RepairOrReinforce(player, request.SourceSlot, item.objectID, 1, request.Station, player, request.Mode == "reinforce", false)
            : Create.Upgrade(player, player, request.Station, request.InputSlot, item.objectID, 1, false);   // D5: target inventory = the player (its upgrade slot), crafter = the forge
        BeforeMaterials(world, player, p, actual);
        if (AIMaintenanceRules.InPlace(request.Mode)) AIPlanner.UnusedMatch(world, player);   // ConfirmRepair names the piece by its slot
        if (!AICraft.QueueCraftAction(world, player, data, out var tick, out why)) { whyShape = why; return false; }
        p.RecordPost(tick, data);
        SetSlotObservation(p, "정상 정비 요청 게시; 소비/장비 변화 미확인");
        return true;
    }
    internal static string Processed(World world, Entity player, PendingHandle handle, bool input) => QueueReady(world, player, handle.Value, input);
    internal static bool Upgraded(World world, Entity player, PendingHandle handle) { var s = Sync(world, player); ObservePending(world, player, s); return handle.Value.Upgraded; }
    internal static bool Received(PendingHandle handle) => handle.Value.TakeConfirmed;
    internal static bool ReceivedIdentity(PendingHandle handle, out int observedLevel)
    {
        var p = handle.Value; observedLevel = p.ReceivedItem.variation;
        return p.TakeConfirmed && p.TakeMove != null && p.TakeMove.MatchesEquipmentReceipt(p.ReceivedItem) && p.TakeMove.beforeFrom.EqualsExact(p.Current)
            && SameObject(p.ReceivedItem, p.Request.BeforeItem);
    }
    internal static string Changes(World world, Entity player, PendingHandle handle)
    {
        var p = handle.Value;
        return p.MaterialDeltas != null
            ? AIMaintenanceFacts.RenderMaterialChanges(p.MaterialDeltas, p.RepairBeforeLevel)
            : MaterialChanges(world, player, p);
    }
    internal static MaintenanceResultFact UpgradeOutcome(World world, Entity player, PendingHandle handle, bool upgraded)
    {
        var p = handle.Value;
        if (p.Leftover != null) return MaintenanceResultFact.TextOutcome(AIMaintenanceFacts.LeftoverTaken(p.Leftover));
        var deltas = p.MaterialDeltas ?? ReadMaterialDeltas(world, player, p);
        return MaintenanceResultFact.UpgradeOutcome(upgraded, deltas, p.MaterialDeltas != null && p.RepairBeforeLevel);
    }
    internal static string LiveTarget(World world, Entity player, MaintenanceRequest request, PendingHandle handle)
    {
        if (!ReferenceEquals(request.World, world) || request.Player != player || request.Owner != AIAgent.Cur.Id) return "정비 실행 중 월드/캐릭터/플레이어 신원 변경";
        var p = handle?.Value;
        bool ownSlotOnly = request.Mode == "recover" || p?.PostedKind == "take";   // D5: taking back from the own upgrade slot needs no forge
        if (!ownSlotOnly)
        {
            if (!Station(world, player, request.Station, Facility(request.Mode), out var tile, out int input, out string why) || math.any(tile != request.Tile) || input != request.InputSlot) return why ?? "정비 시설 위치/입력 변경";
            if (math.distance(AIBody.Pos(world, player).xz, (float2)tile) > AICraft.StationRange) return "정비 관측 중 시설 거리 이탈";
        }
        else if (AIInventory.UpgradeSlot(world, player) != request.InputSlot) return "자기 업그레이드 칸 위치 변경";
        if (AIMaintenanceRules.InPlace(request.Mode))
        {
            if (!AIInventory.Can(world, player, request.SourceSlot, SlotAct.Own) || AIInventory.IsCarried(world, player, request.SourceSlot) == request.SourceGear || !AIInventory.Read(world, player, request.SourceSlot, out var target) || !AIInventory.Identity(target, request.BeforeItem)) return $"게시한 {AIMaintenanceRules.ModeWord(request.Mode)} 대상 슬롯/활성 프리셋/물품 신원 변경";
        }
        else if (p?.PutConfirmed == true && p.PostedKind != "take")
        {
            if (!AIInventory.Read(world, player, request.InputSlot, out var target) || !SameObject(target, request.BeforeItem)) return "자기 pending 물품 신원 변경; 다른 물건으로 대체하지 않음";
            if (p.Upgraded && !target.EqualsExact(p.Current)) return "확인된 업그레이드 물품의 정확 snapshot이 바뀜; 재채택/회수 없음";
            if (target.variation != request.BeforeItem.variation && target.variation != request.ExpectedLevel) return "자기 pending에 예상과 다른 레벨; 재요청/대체 실행 없음";
        }
        return null;
    }
    internal static bool ConfirmRepair(World world, Entity player, MaintenanceRequest request, PendingHandle handle, out MaintenanceResultFact outcome, bool lateObserver = false, string stationMissingWhy = "")
    {
        var p = handle.Value; bool reinforce = request.Mode == "reinforce";
        if (p.DrewNear) AIBase.NoteButtonChests(world, player, request.Station);
        int slot = request.Pin == null ? request.SourceSlot : request.Pin.Out ? -1 : request.Pin.Slot;   // where the piece is now (-1: it left the bag)
        if (!AIInventory.Read(world, player, slot, out var item))
        {
            outcome = MaintenanceResultFact.RepairOutcome(false, lateObserver, false, ItemFactOf(request.BeforeItem), MaintenanceItemFact.Empty, Array.Empty<MaintenanceMaterialDelta>(), stationMissingWhy, reinforce);
            RecordRepairConfirmed(Sync(world, player), p, false);
            return false;
        }
        bool same = AIInventory.Identity(item, request.BeforeItem);
        int confirmed = AIMaintenanceRules.InPlaceConfirmed(request.Mode, same, request.BeforeItem.amount, item.amount, request.ExpectedAmount);
        outcome = MaintenanceResultFact.RepairOutcome(confirmed == 1, lateObserver, true, ItemFactOf(request.BeforeItem), ItemFactOf(item), ReadMaterialDeltas(world, player, p), stationMissingWhy, reinforce);
        if (confirmed == 1) NoteGearMove(slot, request.BeforeItem, GearSlotChangeKind.Repaired);
        if (confirmed == 1) AIPlanner.UnusedRepaired(item.objectID, item.variation, request.SourceSlot, item.amount);   // the gear records stand as the request found them
        RecordRepairConfirmed(Sync(world, player), p, confirmed == 1);
        return confirmed == 1;
    }
    private static void RecordRepairConfirmed(State s, Pending p, bool repaired)
    {
        if (s == null || p == null) return;
        var rg = s.RepairGoal;
        if (rg == null) return;
        string itemId = p.Request != null && p.Request.BeforeItem.objectID != ObjectID.None ? p.Request.BeforeItem.objectID.ToString() : "";
        int slot = p.Request != null ? p.Request.Pin?.Shown ?? p.Request.SourceSlot : -1;
        if (rg.RecordConfirmed(p.Run, p.PostedRev, repaired, slot, itemId))
        {
            if (p.Request != null && !string.IsNullOrEmpty(p.Request.Where))
            {
                AIBrain.NotifyDestApproachProgress(p.Request.Where);
                AIExperience.FacilityOk(AIGoals.Goal, p.Request.Mode, itemId, p.Request.Where);
            }
            return;
        }
        if (!repaired && p.PostedRev == rg.GoalRev && slot >= 0)
            rg.NoteUnconfirmedRetry(p.Run, slot);
    }
    internal static void Complete(World world, Entity player, PendingHandle handle, MaintenanceResultFact outcome, int runId = 0)
    {
        var s = Sync(world, player);
        var target = handle?.Value;
        var slotKind = SlotKindOf(s, target);
        RecordOutcome(s, outcome, AIGoals.GoalRevision, runId, slotKind);
        if (ReferenceEquals(s.Pending, target)) s.Pending = null;
        if (ReferenceEquals(s.Repair, target)) s.Repair = null;
        if (ReferenceEquals(s.Salvage, target)) s.Salvage = null;
    }
    internal static void Retain(World world, Entity player, PendingHandle handle, string result, int runId = 0)
    {
        var s = Sync(world, player);
        RecordRetain(s, handle?.Value, runId, result);
    }
    internal static void CleanupIntent(World world, Entity player, PendingHandle handle, int runId = 0)
    {
        if (handle == null || !States.TryGetValue(AIAgent.Cur, out var s) || !ReferenceEquals(s.World, world) || s.Player != player) return;
        var p = handle.Value;
        if (p.Posted || p.PutConfirmed) return;
        var slotKind = SlotKindOf(s, p);
        if (slotKind == MaintenanceSlotKind.Pending) s.Pending = null;
        else if (slotKind == MaintenanceSlotKind.Repair) s.Repair = null;
        else if (slotKind == MaintenanceSlotKind.Salvage) s.Salvage = null;
        else return;
        RecordOutcome(s, "게시/로컬 큐 등록·실제 투입이 없던 정비 intent 정리; 물품/목표 변경 없음", AIGoals.GoalRevision, runId, slotKind);
    }

    // Nearest remembered repair station currently loaded on the server.
    private static Entity RepairStationKnown(World world, Entity player, out int2 tile)
    {
        tile = default; Entity best = Entity.Null; float bd = float.MaxValue; var me = AIBody.Pos(world, player).xz;
        var known = new HashSet<int2>();
        foreach (var s in KnownStationsFor(world, player, "repair")) known.Add(s.tile);
        if (known.Count == 0) return Entity.Null;
        var em = world.EntityManager;
        foreach (var (e, pos) in FindStations(world, ObjectID.SalvageAndRepairStation))
        {
            if (em.HasComponent<PlayerGhost>(e)) continue;
            var t = AIBody.TileOf(pos);
            if (!known.Contains(t)) continue;
            float d = math.distance((float2)t, me);
            if (d < bd) { bd = d; best = e; tile = t; }
        }
        return best;
    }
    // one piece's repair ScrapPart as maintain_options counts it: the game's cost at the known station (the bag slot read with the level its
    // variation is and any cost cut — ReadCosts), else the formula at its own level (its variation's prefab: FullRepair(level, repairCostMultiplier),
    // the missing share); -1 when neither can be read. slot < 0 (a chest piece): the formula only
    private static int RepairCostOf(World world, Entity player, ContainedObjectsBuffer item, int slot, int max, Entity station, int2 stTile, out bool byGame)
    {
        byGame = false;
        if (station != Entity.Null && slot >= 0)
        {
            var req = new MaintenanceRequest { Mode = "repair", World = world, Player = player, SourceSlot = slot, BeforeItem = item, Station = station, Tile = stTile };
            if (ReadCosts(world, player, station, "repair", item, req, out _))
            {
                int scrap = 0; foreach (var cost in req.Costs) if (cost.Item == ObjectID.ScrapPart) scrap += cost.Needed;
                byGame = true; return scrap;
            }
        }
        if (Bank(world, out var bank))
        {
            var em = world.EntityManager; Entity varied = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob, item.variation);
            if (varied != Entity.Null && em.Exists(varied) && em.HasComponent<DurabilityCD>(varied) && em.HasComponent<LevelCD>(varied))
                return AIGearCompare.RepairScrap(AIGearCompare.FullRepair(em.GetComponentData<LevelCD>(varied).level, em.GetComponentData<DurabilityCD>(varied).repairCostMultiplier), item.amount, max);
        }
        return -1;
    }
    // ScrapPart held across bag, usable shared chests, and tracked graves.
    private static ScrapHave ScrapHad(World world, Entity player)
    {
        var h = new ScrapHave();
        Main(world, player).TryGetValue(ObjectID.ScrapPart, out h.Bag);
        try { h.Shared = Math.Max(0, AIShare.Usable(ObjectID.ScrapPart.ToString()).MineChestNow); } catch { }
        try
        {
            foreach (var (loss, _) in AIVitals.TrackedGraves())
                if (!loss.Gone && loss.Items.TryGetValue(ObjectID.ScrapPart.ToString(), out int n) && n > 0) { h.Graves += n; if (h.GraveAt == "") h.GraveAt = "tile:" + loss.GraveX + "," + loss.GraveZ; }
        }
        catch { }
        return h;
    }
    // (2) the bag's salvage candidates as the salvage step would take them (a carried slot, not worn, not the hand, not the chosen
    // pick / weapon, a kind the game salvages), picked one after another (AIGearCompare.Pick, I13 as corrected)
    private static List<SalvageOption> SalvageOptions(World world, Entity player)
    {
        var all = new List<SalvageOption>(); int miners = 0, weapons = 0;
        int held = AIInventory.HeldSlot(world, player);
        bool hasPick = AIInventory.TryChosenHand(world, player, true, out int pick, out _, out _), hasWeapon = AIInventory.TryChosenHand(world, player, false, out int weapon, out _, out _);
        foreach (int i in AIInventory.CarriedSlots(world, player))
        {
            if (!AIInventory.Read(world, player, i, out var x) || x.objectID == ObjectID.None) continue;
            var info = AIInventory.Info(x); if (info == null) continue;
            bool mines = AIHandCapabilities.Mines(info.objectType.ToString(), x.objectID.ToString()), wpn = AIHandCapabilities.IsWeapon(info.objectType.ToString());
            bool broken = PlayerController.ItemIsBroken(x.objectData);
            if (!broken) { if (mines) miners++; if (wpn) weapons++; }
            if (AIMaintenanceRules.SalvagePlace(true, false, i == held, hasPick && pick == i || hasWeapon && weapon == i) != null || SalvageKind(world, x) != null) continue;
            var req = new MaintenanceRequest(); if (!SalvageExpect(world, x, req, out _)) continue;
            int max = AIGearState.MaxDurability(x);
            all.Add(new SalvageOption { Id = x.objectID.ToString(), Slot = i, Percent = max > 0 ? AIGearWear.Percent(x.amount, max) : 100, Level = Math.Max(0, x.variation), Scrap = req.ExpectedScrap, Broken = broken, Mines = mines, Weapon = wpn });
        }
        return AIGearCompare.Pick(all, miners, weapons);
    }

    private static AICandidate MakeStationWalkCandidate(int2 stand, LifeSelection chosen, bool progress)
    {
        var move = AIApproach.WalkCandidate(stand, "기억한 정비 시설", progress, WalkTargetKind.Maintenance);
        move.life = chosen;
        return move;
    }

    private static RepairSlotProbe ProbeRepairSlot(World world, Entity player, int slot, string mode)
    {
        bool elig = TryCheckRepairSlot(world, player, slot, mode, out var item, out _, out _, out bool rf, out bool full);
        return new RepairSlotProbe
        {
            Eligible = elig,
            ReadFailed = rf,
            AlreadyFull = full,
            ItemId = item.objectID != ObjectID.None ? item.objectID.ToString() : "",
            Variation = item.variation,
            AuxDataIndex = item.auxDataIndex,
        };
    }

    // Initializes goal-scoped repair queue and station pin immediately after GoalRevision increments. pins: the plan step's (null: none).
    public static void OnGoalSet(World world, Entity player, AIGoal g, List<SlotPin> pins = null)
    {
        AIInventory.WatchSlots(world, player);
        if (world == null || !world.IsCreated || player == Entity.Null || g == null || !g.IsReal || g.kind != GoalKind.Maintenance)
            return;
        var s = Sync(world, player);
        bool isBatch = AIMaintenanceRules.BatchInPlace(g.mode, g.slots, g.all);
        bool inPlace = AIMaintenanceRules.InPlace(g.mode);
        var rg = new GoalRepairState { GoalRev = AIGoals.GoalRevision, IsBatch = isBatch, Mode = inPlace ? g.mode : "repair" };
        if (inPlace)
        {
            string itemFilter = g.item != ObjectID.None ? g.item.ToString() : "";
            AIMaintenanceScript.InitRepairQueue(
                rg,
                g.slots,
                g.all,
                g.slot,
                itemFilter,
                sl => ProbeRepairSlot(world, player, sl, g.mode),
                () =>
                {
                    var ranks = QueueRanks(world, player, g.mode, out bool anyRf);
                    return (ranks, anyRf);
                });
        }
        s.RepairGoal = rg;
        s.SalvageGoal = null;
        if (g.mode == "salvage" && IsBatchSalvage(g))
        {
            bool isUnused = g.from == "unused";
            var sg = new GoalSalvageState
            {
                GoalRev = AIGoals.GoalRevision,
                FromUnused = isUnused,
                TargetCount = isUnused ? g.count : g.slots.Length,
                Phase = UnusedSalvagePhase.Loading,
            };
            if (!isUnused && g.slots != null)
            {
                for (int i = 0; i < g.slots.Length; i++)
                {
                    var at = PinAt(world, player, g.slots[i], pins);
                    AISlotPins.Keep(pins, at.Pin);
                    sg.Queue.Add(at);
                }
            }
            s.SalvageGoal = sg;
        }
    }

    // The salvage goal just set from:"unused" is a plan step started again: what the step salvaged before counts.
    internal static void CarrySalvageDone(int done)
    {
        if (RunningUnusedSalvage() is GoalSalvageState sg) sg.DoneBefore = done;
    }
    // What the running salvage from:"unused" has done, with what its step did before (0: another goal).
    internal static int UnusedSalvageDone() => RunningUnusedSalvage()?.DoneInAll ?? 0;
    private static GoalSalvageState RunningUnusedSalvage()
        => AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s) && s.SalvageGoal != null && s.SalvageGoal.FromUnused && s.SalvageGoal.GoalRev == AIGoals.GoalRevision ? s.SalvageGoal : null;

    // Returns remaining uncompleted repair slot indices for the current goal revision, or null if inactive.
    public static int[] RemainingRepairSlots()
    {
        if (AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s) && s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision)
            return GoalRepairState.CopyRemainingSlots(s.RepairGoal);
        return null;
    }

    // Clears per-goal repair and salvage batch state when a goal ends.
    public static void OnGoalEnded()
    {
        if (AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s))
        {
            s.RepairGoal = null;
            s.SalvageGoal = null;
        }
    }

    internal static void RecordUnusedTaken(World world, Entity player, int receivedSlot, ContainedObjectsBuffer received, int salvageGoalRev)
    {
        AIInventory.WatchSlots(world, player);
        if (receivedSlot < 0 || received.objectID == ObjectID.None || AIAgent.Cur == null) return;
        if (!States.TryGetValue(AIAgent.Cur, out var s) || s.SalvageGoal == null) return;
        if (!s.SalvageGoal.FromUnused || s.SalvageGoal.GoalRev != AIGoals.GoalRevision) return;
        if (salvageGoalRev <= 0 || salvageGoalRev != s.SalvageGoal.GoalRev) return;
        s.SalvageGoal.RecordTaken(receivedSlot, received.objectID.ToString(), AIInventory.Stamp(received));
    }

    internal static string ActivePinnedWhere()
    {
        if (AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s))
        {
            if (s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision && !string.IsNullOrEmpty(s.RepairGoal.PinnedWhere))
                return s.RepairGoal.PinnedWhere;
            if (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision && !string.IsNullOrEmpty(s.SalvageGoal.PinnedWhere))
                return s.SalvageGoal.PinnedWhere;
        }
        return "";
    }

    internal static string PartialDoneSummary()
    {
        if (AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s))
        {
            if (s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision)
            {
                string rep = s.RepairGoal.PartialDoneWords();
                if (!string.IsNullOrEmpty(rep)) return rep;
            }
            if (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision)
                return s.SalvageGoal.PartialDoneWords();
        }
        return "";
    }

    internal static int ConfirmedRepairCount()
    {
        int n = 0;
        if (AIAgent.Cur != null && States.TryGetValue(AIAgent.Cur, out var s))
        {
            if (s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision) n += s.RepairGoal.DoneItems.Count;
            if (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision) n += s.SalvageGoal.DoneItems.Count;
        }
        return n;
    }

    internal static string AlternativeStationNote(World world, Entity player, string mode, string excludeWhere)
    {
        var others = new List<string>();
        foreach (var st in KnownStationsFor(world, player, mode))
        {
            if (string.Equals(st.where, excludeWhere, StringComparison.Ordinal)) continue;
            if (others.Count < 3) others.Add(st.where);
        }
        return others.Count == 0 ? "" : "다른 아는 시설: " + string.Join(", ", others);
    }

#pragma warning disable CS0618
    // Reads item level, rarity, and max durability from game lookups.
    internal static bool ReadItemTier(World world, ContainedObjectsBuffer item, out int level, out int rarity, out int maxDurability)
    {
        level = 0; rarity = 0; maxDurability = 0;
        if (item.objectID == ObjectID.None) return false;
        var info = AIInventory.Info(item) ?? PugDatabase.GetObjectInfo(item.objectID, item.variation);
        if (info == null || info.isStackable) return false;
        rarity = (int)info.rarity;
        maxDurability = AIGearState.MaxDurability(item);
        int prefabLevel = 0;
        if (Bank(world, out var bank))
        {
            var em = world.EntityManager;
            Entity primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob, item.variation);
            if (primary != Entity.Null && em.Exists(primary) && em.HasComponent<LevelCD>(primary))
                prefabLevel = em.GetComponentData<LevelCD>(primary).level;
        }
        level = item.variation > 0 ? item.variation : prefabLevel;
        return true;
    }

    // alreadyFull: at the durability the mode makes (TargetAmount).
    private static bool TryCheckRepairSlot(World world, Entity player, int slot, string mode, out ContainedObjectsBuffer item, out bool gear, out int maxDurability, out bool readFailed, out bool alreadyFull)
    {
        item = default; gear = false; maxDurability = 0; readFailed = false; alreadyFull = false;
        gear = !AIInventory.IsCarried(world, player, slot);
        if (!AIInventory.Can(world, player, slot, SlotAct.Own)) return false;
        if (!AIInventory.Read(world, player, slot, out item)) { readFailed = true; return false; }
        if (item.objectID == ObjectID.None) return false;
        var info = AIInventory.Info(item);
        if (info == null) { readFailed = true; return false; }
        if (info.isStackable) return false;
        try
        {
            var q = world.GetExistingSystemManaged<PugQuerySystem>();
            if (q == null || !q.TryGetSingleton<PugDatabase.DatabaseBankCD>(out var bank)) { readFailed = true; return false; }
            var primary = PugDatabase.GetPrimaryPrefabEntity(item.objectID, bank.databaseBankBlob, item.variation);
            if (primary == Entity.Null) { readFailed = true; return false; }
            var durability = q.GetComponentLookup<DurabilityCD>(true);
            if (!durability.TryGetComponent(primary, out var d) || d.maxDurability <= 0) return false;
            maxDurability = d.maxDurability;
            if (item.amount >= AIMaintenanceRules.TargetAmount(mode, d.maxDurability)) { alreadyFull = true; return false; }
            return InventoryUtility.CanBeRepaired(primary, item, q.GetBufferLookup<LevelEntitiesBuffer>(true), durability, mode == "reinforce");
        }
        catch { readFailed = true; return false; }
    }
#pragma warning restore CS0618

    private static List<MaintSlotRank> CollectRepairRanks(World world, Entity player, out bool anyReadFailed)
    {
        anyReadFailed = false;
        var list = new List<MaintSlotRank>();
        foreach (var source in AIInventory.SlotsFor(world, player, SlotAct.Own))
        {
            int slot = source.slot;
            bool ok = TryCheckRepairSlot(world, player, slot, "repair", out var item, out _, out int maxDur, out bool rf, out _);
            if (rf) { anyReadFailed = true; continue; }
            if (!ok || maxDur <= 0) continue;
            ReadItemTier(world, item, out int level, out int rarity, out _);
            list.Add(new MaintSlotRank
            {
                Slot = slot,
                ItemId = item.objectID.ToString(),
                Id = (int)item.objectID,
                Variation = item.variation,
                AuxDataIndex = item.auxDataIndex,
                Level = level,
                Rarity = rarity,
                Amount = item.amount,
                MaxDurability = maxDur,
            });
        }
        return list;
    }

    // Returns true when an in-view station is within station range or reachable by a usable direct walk-only route without digging.
    internal static bool CanActAtVisibleStation(World world, Entity player, ObjectID stationId, int2 tile)
    {
        float dist = math.distance(AIBody.Pos(world, player).xz, (float2)tile);
        if (dist <= AICraft.StationRange) return true;
        var stands = AICraft.DirectWalkStandsFor(world, player, stationId, tile, AICraft.StationRange);
        bool walkRoute = stands.Count > 0 && AIBrain.CanUseApproachPlan(AIApproach.FirstCached(world, player, stands, out _, out _, walkOnly: true));
        return AIMaintenanceScript.CanActAtVisible(dist, AICraft.StationRange, walkRoute);
    }

    // Evaluates known maintenance stations with unified approach-route acceptance for both candidate loading and approach probing.
    private static void BuildStationOptions(
        World world, Entity player, float3 pos,
        List<(string where, ObjectID id, int2 tile, Entity visibleEntity, bool inView, long seenUnix)> known,
        Func<string, bool> isExhausted,
        List<(string where, ObjectID id, int2 tile, Entity visibleEntity, bool inView, long seenUnix)> usableKnown,
        List<MaintStationOption> options,
        List<(int2 stand, TunnelPlan route, string routeWhy)> routes)
    {
        float2 mePos = pos.xz;
        for (int i = 0; i < known.Count; i++)
        {
            var st = known[i];
            if (!st.inView && AIVision.CanSee(pos, st.tile)) continue;
            bool canAct = st.inView && CanActAtVisibleStation(world, player, st.id, st.tile);
            int2 stand = default;
            TunnelPlan route = null;
            string routeWhy = "";
            if (!canAct)
            {
                var mem = new AIMemory.Station { id = st.id, tile = st.tile, seenUnix = st.seenUnix };
                route = AIApproach.FirstCached(world, player, AICraft.StandTilesFor(world, player, mem), out stand, out routeWhy);
                if (!AIBrain.CanUseApproachPlan(route))
                {
                    var rootStands = AICraft.RootStandTilesFor(world, player, mem);
                    if (rootStands.Count > 0)
                    {
                        var rootRoute = AIApproach.FirstCached(world, player, rootStands, out int2 rootStand, out string rootWhy);
                        if (AIBrain.CanUseApproachPlan(rootRoute)) { route = rootRoute; stand = rootStand; routeWhy = rootWhy; }
                    }
                }
            }
            bool routeUsable = AIBrain.CanUseApproachPlan(route);
            usableKnown?.Add(st);
            options.Add(new MaintStationOption
            {
                Where = st.where,
                X = st.tile.x,
                Y = st.tile.y,
                InView = st.inView,
                CanActNow = canAct,
                HasCachedRoute = routeUsable,
                RouteSteps = routeUsable ? route.path.Count : -1,
                Dist = math.distance(mePos, (float2)st.tile),
                Exhausted = isExhausted != null && isExhausted(st.where),
            });
            routes.Add((stand, routeUsable ? route : null, routeUsable ? "" : AIBrain.ApproachRouteRejectWhy(route, routeWhy)));
        }
    }

    // A posted repair, upgrade / recover or salvage request the server has not shown as processed yet.
    internal static bool Waiting(World world, Entity player)
    {
        var s = Sync(world, player); ObservePending(world, player, s);
        return Waiting(world, player, s);
    }
    private static bool Waiting(World world, Entity player, State s)
        => s.Repair != null || s.Pending != null && s.Pending.Posted && QueueReady(world, player, s.Pending, false) != null
            || s.Salvage != null && s.Salvage.Posted && QueueReady(world, player, s.Salvage, false) != null;

    // Shared server-authoritative pre-check used by both script candidate loading and destination approach probing.
    internal static bool PreCheckGoalAction(
        World world, Entity player, AIGoal g,
        out StepWhy blockKind, out string blockWhy, out List<string> relatedItems,
        out bool postedWaiting, out bool upgradePendingHold, out string upgradePendingItem,
        out bool allSkippedFull, out bool readFailed, out int readFailCount,
        out bool unconfirmedLimit, bool countReadFailure = true)
    {
        AIInventory.WatchSlots(world, player);
        blockKind = StepWhy.None; blockWhy = ""; relatedItems = null;
        postedWaiting = false; upgradePendingHold = false; upgradePendingItem = "";
        allSkippedFull = false; readFailed = false; readFailCount = 0; unconfirmedLimit = false;

        if (g == null || !g.IsReal || g.kind != GoalKind.Maintenance || !AIMaintenanceRules.Mode(g.mode))
        {
            blockKind = StepWhy.Stalled; blockWhy = "유효한 정비 목표가 아님";
            return false;
        }
        var s = Sync(world, player);
        ObservePending(world, player, s);

        if (Waiting(world, player, s)) { postedWaiting = true; return true; }

        switch (g.mode)
        {
            case "recover":
                if (s.Pending == null || !s.Pending.PutConfirmed)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "현재 회수할 자기 투입 pending 물품 없음";
                    return false;
                }
                if (s.Pending.Lost != null)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = LostText(s.Pending);
                    relatedItems = s.Pending.Current.objectID != ObjectID.None ? new List<string> { s.Pending.Current.objectID.ToString() } : null;
                    return false;
                }
                if (AIInventory.UpgradeSlot(world, player) != s.Pending.Request.InputSlot)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "자기 업그레이드 칸 위치가 바뀜";
                    return false;
                }
                return !RecoveryNoRoom(world, player, s.Pending, ref blockKind, ref blockWhy, ref relatedItems);

            case "upgrade":
                if (s.Pending != null)
                {
                    if (s.Pending.Upgraded && SameOriginalGoal(s.Pending))
                        return !RecoveryNoRoom(world, player, s.Pending, ref blockKind, ref blockWhy, ref relatedItems);
                    upgradePendingHold = true;
                    upgradePendingItem = s.Pending.Current.objectID != ObjectID.None ? s.Pending.Current.objectID.ToString() : "";
                    blockKind = StepWhy.Stalled;
                    blockWhy = "기존 미회수 업그레이드 물품이 자기 업그레이드 칸에 남아 있음 — recover로 회수 뒤 다시 업그레이드";
                    return false;
                }
                if (g.slot < 0)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "업그레이드 대상 슬롯이 지정되지 않음";
                    relatedItems = g.item != ObjectID.None ? new List<string> { g.item.ToString() } : null;
                    return false;
                }
                if (!Eligible(world, player, g.slot, "upgrade", out var upItem, out _))
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "선택 슬롯의 장비가 업그레이드 대상이 아님";
                    relatedItems = g.item != ObjectID.None ? new List<string> { g.item.ToString() } : null;
                    return false;
                }
                string upChanged = AIMaintenanceRules.SlotItemChanged(g.item == ObjectID.None ? "" : g.item.ToString(), upItem.objectID.ToString(), g.slot);
                if (upChanged != null)
                {
                    blockKind = StepWhy.Stalled; blockWhy = upChanged;
                    relatedItems = new List<string> { upItem.objectID.ToString() };
                    return false;
                }
                int upSlot = AIInventory.UpgradeSlot(world, player);
                if (upSlot < 0 || !AIInventory.Read(world, player, upSlot, out var curUp) || curUp.objectID != ObjectID.None)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = upSlot < 0 ? "플레이어 업그레이드 칸(UpgradeSlotCD) 없음" : AIMaintenanceRules.UpgradeSlotUnclear;
                    relatedItems = new List<string> { upItem.objectID.ToString() };
                    return false;
                }
                if (AIInventory.Destination(world, player, upItem, true, out int upRoom) < 0 || upRoom < 1)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "업그레이드 전 main 가방 회수 공간 없음";
                    relatedItems = new List<string> { upItem.objectID.ToString() };
                    return false;
                }
                if (!AIInventory.CanRemove(world, player, g.slot))
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = "선택 장비 출발 슬롯 꺼내기 제한";
                    relatedItems = new List<string> { upItem.objectID.ToString() };
                    return false;
                }
                string capWhy = AIInventory.CapacityAfterRemoval(world, player, g.slot);
                if (capWhy != null)
                {
                    blockKind = StepWhy.Stalled; blockWhy = capWhy;
                    relatedItems = new List<string> { upItem.objectID.ToString() };
                    return false;
                }
                return true;

            case "salvage":
            {
                var sg = SalvageGoal();
                if (sg == null)
                {
                    blockKind = StepWhy.Stalled;
                    blockWhy = AIMaintenanceRules.SalvageForm(g.item == ObjectID.None ? null : g.item.ToString(), g.slot);
                    return false;
                }
                if (IsBatchSalvage(sg))
                {
                    if (s.SalvageGoal == null || s.SalvageGoal.GoalRev != AIGoals.GoalRevision)
                    {
                        // which pieces the slots meant is known only when the goal is set
                        if (sg.from != "unused") { blockKind = StepWhy.Stalled; blockWhy = AIMaintenanceRules.SalvagePinned(false, false); return false; }
                        OnGoalSet(world, player, sg);
                    }
                    var bg = s.SalvageGoal;
                    if (bg.FromUnused) AIPlanner.UnusedSalvageHold(world);
                    if (bg.IsCompleted) return true;
                }
                var ended = EndedFor(s, sg);
                if (ended != null)
                {
                    if (ended.Stage == 0) { postedWaiting = true; return true; }
                    return true;
                }
                if (s.Salvage != null)
                {
                    if (!s.Salvage.PutConfirmed || s.Salvage.PostedKind != "put") { postedWaiting = true; return true; }
                    string rWhy = ResumeWhy(world, player, s, s.Salvage, sg);
                    if (rWhy != null)
                    {
                        blockKind = StepWhy.Stalled;
                        blockWhy = SalvageText(s.Salvage) + "; " + rWhy;
                        string rItem = s.Salvage.Request != null && s.Salvage.Request.BeforeItem.objectID != ObjectID.None ? s.Salvage.Request.BeforeItem.objectID.ToString() : (sg.item != ObjectID.None ? sg.item.ToString() : "");
                        relatedItems = string.IsNullOrEmpty(rItem) ? null : new List<string> { rItem };
                        return false;
                    }
                    return true;
                }
                if (IsBatchSalvage(sg))
                {
                    var bg = s.SalvageGoal;
                    if (bg.FromUnused)
                    {
                        if (bg.Phase == UnusedSalvagePhase.Loading || bg.Carried.Count == 0)
                        {
                            var scan = ScanUnusedChests(world, player, sg.item);
                            if (scan.Ready && scan.Cands.Count == 0 && bg.Carried.Count == 0)
                            {
                                // a chest sorted since the last match holds its pieces in other slots than their records: matched once more before nothing is said to be left
                                AIPlanner.UnusedMatch(world, player, chests: true);
                                scan = ScanUnusedChests(world, player, sg.item);
                            }
                            if (scan.Ready) bg.Left = scan.Left;
                            int empty = CountNonHeldEmptyMainBag(world, player);
                            StepWhy noCandWhy = !scan.Ready ? StepWhy.ChestUnknown : scan.Cands.Count == 0 ? StepWhy.NoItem : StepWhy.None;
                            var next = bg.AdvanceUnusedPhase(empty, scan.Cands.Count > 0, noCandWhy, out StepWhy advBlock);
                            if (next == UnusedSalvageStep.Done || next == UnusedSalvageStep.TakeNext) return true;
                            if (next == UnusedSalvageStep.Block)
                            {
                                blockKind = advBlock;
                                blockWhy = advBlock == StepWhy.BagNoRoom ? "가방에 안 씀 장비를 꺼내 담을 빈칸이 없음" : scan.Why;
                                relatedItems = sg.item != ObjectID.None ? new List<string> { sg.item.ToString() } : null;
                                return false;
                            }
                        }
                        if (!ActiveSalvageTarget(s, sg, out string uItem, out int uSlot, out _, out _, out _))
                        {
                            blockKind = StepWhy.Stalled;
                            blockWhy = "꺼내 온 분해 대상 슬롯을 확인할 수 없음";
                            return false;
                        }
                        string uWhy = SalvageSlot(world, player, uSlot, uItem, uSlot, out var uObj) ?? PinWhy(s, sg, uObj);
                        if (uWhy != null)
                        {
                            blockKind = StepWhy.Stalled; blockWhy = uWhy;
                            relatedItems = new List<string> { uItem };
                            return false;
                        }
                        return true;
                    }
                    if (!ActiveSalvageTarget(s, sg, out string bItem, out int bSlot, out _, out _, out _))
                    {
                        blockKind = StepWhy.Stalled;
                        blockWhy = "지정한 분해 슬롯의 대상을 확인할 수 없음";
                        return false;
                    }
                    string bWhy = SalvageSlot(world, player, bSlot, bItem, bSlot, out var bObj) ?? PinWhy(s, sg, bObj);
                    if (bWhy != null)
                    {
                        blockKind = StepWhy.Stalled; blockWhy = bWhy;
                        relatedItems = new List<string> { bItem };
                        return false;
                    }
                    return true;
                }
                ActiveSalvageTarget(s, sg, out _, out int oneSlot, out _, out _, out _);
                string sWhy = SalvageSlot(world, player, oneSlot, sg.item.ToString(), oneSlot, out var sItem) ?? PinWhy(s, sg, sItem);
                if (sWhy != null)
                {
                    blockKind = StepWhy.Stalled; blockWhy = sWhy;
                    relatedItems = new List<string> { sg.item.ToString() };
                    return false;
                }
                return true;
            }

            case "repair":
            case "reinforce":
            {
                if (s.RepairGoal == null || s.RepairGoal.GoalRev != AIGoals.GoalRevision)
                    OnGoalSet(world, player, g);
                string itemFilter = g.item != ObjectID.None ? g.item.ToString() : "";
                return AIMaintenanceScript.AdvanceRepairQueue(
                    s.RepairGoal,
                    g.slots,
                    g.all,
                    g.slot,
                    itemFilter,
                    countReadFailure,
                    sl => ProbeRepairSlot(world, player, sl, g.mode),
                    () =>
                    {
                        var ranks = QueueRanks(world, player, g.mode, out bool anyRf);
                        return (ranks, anyRf);
                    },
                    MaintenanceScriptParams.Default.MaxNoConfirmRetries,
                    out allSkippedFull,
                    out readFailed,
                    out readFailCount,
                    out unconfirmedLimit,
                    out blockKind,
                    out blockWhy,
                    out relatedItems);
            }
        }
        return true;
    }

    // Loads structured maintenance candidates and facts for StepArea("maintenance").Load.
    internal static void ScriptLoadCandidates(
        World world, Entity player, AIObservation observation, string currentKey,
        AIGoal goal, AIBrain.MaintBuildBox box, List<AICandidate> candidates)
    {
        if (goal == null || box == null) return;
        if (observation == null) observation = AIObservation.Take(world, player, false);
        var s = Sync(world, player);

        // The goal's state now, its queue moved on to the piece to do; false: no piece to look at (the box says why, or the goal is done).
        bool GoalOpen()
        {
            bool preOk = PreCheckGoalAction(world, player, goal,
                out StepWhy preKind, out string preWhy, out var preRel,
                out bool postedWaiting, out bool upgradePendingHold, out string upgradePendingItem,
                out bool allSkippedFull, out bool readFailed, out int readFailCount,
                out bool unconfirmedLimit, countReadFailure: true);

            box.PostedWaiting = postedWaiting;
            box.UpgradePendingHold = upgradePendingHold;
            box.UpgradePendingWhy = preWhy;
            box.UpgradePendingItem = upgradePendingItem;
            box.AllSkippedFull = allSkippedFull;
            box.ReadFailed = readFailed;
            box.ReadFailCount = readFailCount;

            if (postedWaiting || upgradePendingHold || allSkippedFull || readFailed) return false;
            if (!preOk)
            {
                box.BlockedNow = true;
                box.UnconfirmedLimitBlocked = unconfirmedLimit;
                box.BlockedKind = preKind == StepWhy.None ? StepWhy.Stalled : preKind;
                box.BlockedWhy = preWhy;
                box.RelatedItems = preRel;
                return false;
            }
            return !(AIMaintenanceRules.InPlace(goal.mode) && s.RepairGoal != null && s.RepairGoal.IsCompleted);
        }
        if (!GoalOpen()) return;
        if (goal.mode == "salvage" && EndedFor(s, SalvageGoal()) != null) return;
        if (goal.mode == "salvage" && s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision && s.SalvageGoal.IsCompleted) return;

        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < candidates.Count; i++)
            if (!string.IsNullOrEmpty(candidates[i].key)) existingKeys.Add(candidates[i].key);

        void AddMaintCand(AICandidate c, MaintRole role, string stWhere, int tSlot)
        {
            if (c == null || string.IsNullOrEmpty(c.key) || c.key == currentKey) return;
            if (box.MetaByKey.ContainsKey(c.key)) return;
            box.MetaByKey[c.key] = new AIBrain.MaintRowMeta { Role = role, StationWhere = stWhere ?? "", TargetSlot = tSlot };
            box.SuppliedActionCount++;
            box.SuppliedMaintKeys.Add(c.key);
            if (existingKeys.Add(c.key))
            {
                candidates.Add(c);
                if (c.kind == "dig" && c.exploreDig == 0 && !c.digBlind)
                    box.LateDigs.Add(c);
            }
        }

        if (goal.mode == "salvage" && s.SalvageGoal != null && s.SalvageGoal.FromUnused && s.SalvageGoal.GoalRev == AIGoals.GoalRevision
            && s.SalvageGoal.Phase == UnusedSalvagePhase.Loading && s.Salvage == null)
        {
            bool taking = AIBody.Current is InventorySkill cur && cur.IsSalvageTake && cur.Status == SkillStatus.Running;
            AICandidate takeCand; StepWhy takeFailKind; string takeFailWhy;
            while (true)
            {
                var scan = ScanUnusedChests(world, player, goal.item);
                bool rests = false;
                takeCand = null;
                takeFailKind = scan.Ready ? StepWhy.NoItem : StepWhy.ChestUnknown;
                takeFailWhy = scan.Why;
                if (scan.Cands.Count > 0)
                    takeCand = UnusedTakeCandidate(world, player, observation, currentKey, s.SalvageGoal, scan.Cands, out rests, out takeFailKind, out takeFailWhy);
                if (taking || takeCand != null && !rests || s.SalvageGoal.Carried.Count > 0 || s.SalvageGoal.Rematched) break;
                // none to take now: a chest sorted since the last match may hold one in another slot than its record
                s.SalvageGoal.Rematched = true;
                AIPlanner.UnusedMatch(world, player, chests: true);
            }
            var tried = AIBrain.LastScrapFailure(out string triedItem);
            if (tried != null) { box.ScrapFailure = tried; box.ScrapFailureItem = triedItem; }
            if (takeCand != null)
            {
                AddMaintCand(takeCand, MaintRole.UnusedTake, "", -1);
                return;
            }
            if (s.SalvageGoal.Carried.Count > 0)
            {
                s.SalvageGoal.Phase = UnusedSalvagePhase.Salvaging;
            }
            else
            {
                box.BlockedNow = true;
                box.BlockedKind = takeFailKind == StepWhy.None ? StepWhy.Stalled : takeFailKind;
                box.MoveBlocked = takeFailKind == StepWhy.ChestNoWay;
                box.BlockedWhy = takeFailWhy;
                box.RelatedItems = goal.item != ObjectID.None ? new List<string> { goal.item.ToString() } : null;
                return;
            }
        }

        var baseSel = AILife.ForGoal(goal);
        if (goal.mode == "recover" || (goal.mode == "upgrade" && s.Pending != null && s.Pending.Upgraded && SameOriginalGoal(s.Pending)))
        {
            var rec = Recovery(world, player, baseSel, s);
            if (rec != null)
            {
                AddMaintCand(rec, MaintRole.Recover, s.Pending?.Request?.Where ?? "", s.Pending?.Request?.SourceSlot ?? -1);
                return;
            }
            box.BlockedNow = true;
            box.BlockedKind = StepWhy.Stalled;
            box.BlockedWhy = string.IsNullOrEmpty(s.LastResult) ? "자기 pending 회수 후보를 만들 수 없음" : s.LastResult;
            return;
        }

        string effectiveWhere = goal.where ?? "";
        if (goal.mode == "salvage" && s.Salvage != null && s.Salvage.PutConfirmed && s.Salvage.PostedKind == "put")
            effectiveWhere = s.Salvage.Request.Where;

        var known = KnownStationsFor(world, player, goal.mode);
        var usableKnown = new List<(string where, ObjectID id, int2 tile, Entity visibleEntity, bool inView, long seenUnix)>(known.Count);
        var options = new List<MaintStationOption>(known.Count);
        var routes = new List<(int2 stand, TunnelPlan route, string routeWhy)>(known.Count);
        float2 mePos = observation.pos.xz;
        BuildStationOptions(world, player, observation.pos, known, AIBrain.IsDestApproachExhausted, usableKnown, options, routes);

        string pinned = s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision ? (s.RepairGoal.PinnedWhere ?? "")
            : (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision ? (s.SalvageGoal.PinnedWhere ?? "") : "");
        int pickedIdx = AIMaintenanceScript.ChooseMaintenanceStation(options, effectiveWhere, pinned, out bool directNamed, out _);
        if (pickedIdx < 0)
        {
            string fac = Facility(goal.mode).ToString();
            box.BlockedNow = true;
            box.RelatedItems = new List<string> { fac };
            if (directNamed)
            {
                bool existsExhausted = options.Exists(o => string.Equals(o.Where, effectiveWhere, StringComparison.Ordinal) && o.Exhausted);
                box.BlockedKind = existsExhausted ? StepWhy.Stalled : StepWhy.WrongWhere;
                box.MoveBlocked = existsExhausted;
                box.BlockedWhy = existsExhausted
                    ? $"지정 정비 시설 {effectiveWhere}까지 갈 길을 찾지 못함"
                    : $"지정 정비 시설을 찾을 수 없음({effectiveWhere})";
            }
            else if (options.Count == 0)
            {
                box.BlockedKind = StepWhy.NoItem;
                box.BlockedWhy = $"정비 시설 {fac}이(가) 현재 관측·기억에 없음";
            }
            else
            {
                box.BlockedKind = StepWhy.Stalled;
                box.MoveBlocked = true;
                box.BlockedWhy = $"아는 {fac} 시설까지 갈 길을 찾지 못함";
            }
            return;
        }

        var chosenSt = usableKnown[pickedIdx];
        var chosenOpt = options[pickedIdx];
        var chosenRoute = routes[pickedIdx];
        if (s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision)
            s.RepairGoal.PinnedWhere = chosenSt.where;
        if (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision)
            s.SalvageGoal.PinnedWhere = chosenSt.where;

        var chosenSel = baseSel.Copy();
        chosenSel.Where = chosenSt.where;
        int targetSlot = goal.slot;   // where the piece is now; the selection keeps the number the goal shows it by
        SlotPin targetPin = null;
        void TakeQueuePin()
        {
            var pin = s.RepairGoal.CurrentPin;
            chosenSel.Slot = pin.Shown;
            chosenSel.Item = pin.ItemId;
            targetSlot = pin.Slot;
            targetPin = pin.Pin;
        }
        if (AIMaintenanceRules.InPlace(goal.mode) && s.RepairGoal != null && s.RepairGoal.HasCurrent) TakeQueuePin();
        else if (goal.mode == "salvage" && s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision && s.SalvageGoal.HasCurrent)
        {
            var pin = s.SalvageGoal.CurrentPin;
            chosenSel.Slot = pin.Pin.Shown;
            chosenSel.Item = pin.ItemId;
            targetSlot = pin.Slot;
        }
        chosenSel = AILife.Resolve(chosenSel);

        if (chosenOpt.InView && chosenOpt.CanActNow)
        {
            if (goal.mode == "salvage")
            {
                var sc = SalvageCandidate(world, player, observation, chosenSel, s);
                if (sc != null)
                {
                    AddMaintCand(sc, MaintRole.Salvage, chosenSt.where, targetSlot);
                    return;
                }
                box.BlockedNow = true;
                box.BlockedKind = StepWhy.Stalled;
                box.BlockedWhy = string.IsNullOrEmpty(s.LastResult) ? "분해 실행 조건 미충족" : s.LastResult;
                box.RelatedItems = goal.item != ObjectID.None ? new List<string> { goal.item.ToString() } : null;
                return;
            }

            if (!Station(world, player, chosenSt.visibleEntity, Facility(goal.mode), out var tile, out int input, out string stWhy))
            {
                box.BlockedNow = true; box.BlockedKind = StepWhy.Stalled; box.BlockedWhy = stWhy;
                return;
            }
            var readCosts = new Dictionary<SlotPin, MaintenanceRequest>();
            List<Entity> nearChests = null;
            while (true)   // once, but for a batch reinforcement: a piece whose materials cannot be had is left out and the next one looked at
            {
                if (!AIInventory.Can(world, player, targetSlot, SlotAct.Own) || !AIInventory.Read(world, player, targetSlot, out var item) || item.objectID == ObjectID.None)
                {
                    box.BlockedNow = true; box.BlockedKind = StepWhy.Stalled; box.BlockedWhy = "정비 대상 슬롯을 읽을 수 없음";
                    return;
                }
                var request = new MaintenanceRequest { Mode = chosenSel.Mode, Selection = chosenSel.Copy(), World = world, Owner = AIAgent.Cur.Id, Player = player, SourceSlot = targetSlot, Pin = targetPin, SourceGear = !AIInventory.IsCarried(world, player, targetSlot), BeforeItem = item, Station = chosenSt.visibleEntity, Tile = tile, Where = chosenSt.where, InputSlot = input };
                if (targetPin != null && readCosts.TryGetValue(targetPin, out var readBefore)) UseReadCosts(world, player, request, readBefore, nearChests);
                else if (!ReadUsableCosts(world, player, chosenSt.visibleEntity, chosenSel.Mode, item, request, out string costWhy))
                {
                    s.LastResult = costWhy;
                    box.BlockedNow = true; box.BlockedKind = StepWhy.Stalled; box.BlockedWhy = costWhy;
                    return;
                }
                Dictionary<ObjectID, int> queueShort = null;
                if (AIMaintenanceRules.InPlace(chosenSel.Mode) && chosenSel.MatchesGoal)
                {
                    var needs = QueueNeeds(world, player, s, request, readCosts);
                    NoteGoalCost(s, request, needs);
                    if (needs != null)
                    {
                        queueShort = new Dictionary<ObjectID, int>();
                        foreach (var need in needs)
                        {
                            AIRepairFacts.BatchScrapNeed(new[] { need.Value }, request.Costs.Find(c => c.Item == need.Key)?.Available ?? 0, out _, out _, out _, out int lack);
                            queueShort[need.Key] = lack;
                        }
                        if (s.RepairGoal?.LeavesOut == true && s.RepairGoal.NothingToLose && AIPlanner.CanDepositFirst(world, player))
                        {
                            var first = QueueDepositFirst(world, player, needs, chosenSel.Mode, out string owedItem);
                            if (first.HasValue)
                            {
                                s.LastResult = first.Value.Text;
                                box.BlockedNow = true; box.BlockedKind = StepWhy.ShareShort; box.BlockedWhy = first.Value.Text;
                                box.RelatedItems = new List<string> { owedItem };
                                return;
                            }
                        }
                    }
                }
                string missWhy = Missing(request);
                ChestBlock scrapBlock = null;
                if (missWhy != null && AIMaintenanceRules.InPlace(chosenSel.Mode))
                {
                    var fetch = MaterialFetch(world, player, observation, currentKey, request, chosenSel, tile, out string words, out scrapBlock, queueShort);
                    string triedItem = "";
                    var tried = fetch != null || scrapBlock != null ? AIBrain.LastScrapFailure(out triedItem) : null;
                    if (tried != null) { box.ScrapFailure = tried.WithWords(missWhy + " — " + tried.Words); box.ScrapFailureItem = triedItem; }
                    if (fetch != null)
                    {
                        fetch.progress = true;
                        RecordShortage(s, $"{chosenSt.where} 장비 {AIInventory.Text(item)}: 실제 비용 {CostsText(request)}; {missWhy} — {words}", null);
                        AddMaintCand(fetch, MaintRole.ScrapFetch, chosenSt.where, targetSlot);
                        return;
                    }
                    scrapBlock = AIRepairFacts.AfterTried(scrapBlock, tried);
                }
                // marked as in ExactCandidate
                string depositItem = "";
                var deposit = missWhy == null || scrapBlock?.Kind == StepWhy.BagNoRoom ? DepositFirstFact(request, chosenSel.Mode, out depositItem) : null;
                // While an errand for the materials runs its row is not offered again, so a running errand is no lack.
                if (missWhy != null && !deposit.HasValue && s.RepairGoal?.LeavesOut == true && !AIBrain.MaintWorkRunning)
                {
                    if (s.RepairGoal.DoneItems.Count == 0 && s.RepairGoal.SkippedShort.Count == 0) ReportMissing(s, request, chosenSel, StillLacking(request, out _), scrapBlock);
                    LeaveOutShort(s.RepairGoal, request, scrapBlock);
                    box.ScrapFailure = null; box.ScrapFailureItem = AIRepairFacts.ScrapItemName;
                    nearChests = request.NearChests;
                    if (!GoalOpen()) return;
                    chosenSel = baseSel.Copy();
                    chosenSel.Where = chosenSt.where;
                    TakeQueuePin();
                    chosenSel = AILife.Resolve(chosenSel);
                    continue;
                }
                if (missWhy != null)
                {
                    string msg = ReportMissing(s, request, chosenSel, missWhy, scrapBlock);
                    string partial = s.RepairGoal != null ? s.RepairGoal.PartialDoneWords() : "";
                    var rel = new List<string>();
                    foreach (var c in request.Costs) if (c.Available < c.Needed) rel.Add(c.Item.ToString());
                    box.BlockedNow = true;
                    box.BlockedKind = scrapBlock?.Kind ?? StepWhy.MaterialShort;
                    box.MoveBlocked = scrapBlock?.MoveBlocked == true;
                    box.BlockedWhy = (partial != "" ? partial + ", 남은 슬롯 " + targetSlot + " " + item.objectID + " 막힘: " : "") + msg;
                    box.RelatedItems = rel;
                    return;
                }
                if (deposit.HasValue)
                {
                    s.LastResult = deposit.Value.Text;
                    box.BlockedNow = true; box.BlockedKind = StepWhy.ShareShort; box.BlockedWhy = deposit.Value.Text;
                    box.RelatedItems = new List<string> { depositItem };
                    return;
                }
                if (chosenSel.Mode == "upgrade")
                {
                    if (!AIInventory.Read(world, player, input, out request.BeforeInput) || request.BeforeInput.objectID != ObjectID.None)
                    {
                        box.BlockedNow = true; box.BlockedKind = StepWhy.Stalled;
                        box.BlockedWhy = "자기 업그레이드 칸에 이미 물품이 있음; 옮기거나 자기 pending으로 채택하지 않음";
                        return;
                    }
                }
                string stage = AIMaintenanceRules.InPlace(chosenSel.Mode) ? "max" + request.ExpectedAmount : $"level{request.BeforeLevel}>{request.ExpectedLevel}";
                string stageShape = AIMaintenanceRules.InPlace(chosenSel.Mode) ? "max#" : "level#>#";
                request.Key = $"maintain:{chosenSel.Mode}:{player.Index}.{player.Version}:s{targetSlot}:{Identity(item)}:{chosenSt.visibleEntity.Index}.{chosenSt.visibleEntity.Version}:i{input}:{stage}:one";
                request.NormalizedKey = $"maintain:{chosenSel.Mode}:#:s#:{IdentityShape(item)}:#:i#:{stageShape}:one";
                chosenSel.OfferedCount = 1;
                s.LastShortage = null;
                var cand = new AICandidate
                {
                    kind = "maintain",
                    key = request.Key,
                    entity = chosenSt.visibleEntity,
                    tile = tile,
                    itemId = item.objectID,
                    itemVariation = item.variation,
                    itemCount = 1,
                    life = chosenSel,
                    maintenance = request,
                    progress = true,
                };
                AddMaintCand(cand, chosenSel.Mode == "repair" ? MaintRole.Repair : chosenSel.Mode == "reinforce" ? MaintRole.Reinforce : MaintRole.Upgrade, chosenSt.where, targetSlot);
                return;
            }
        }

        if (chosenRoute.route != null)
        {
            var walk = MakeStationWalkCandidate(chosenRoute.stand, chosenSel, progress: true);
            AddMaintCand(walk, MaintRole.StationWalk, chosenSt.where, targetSlot);
            return;
        }

        // Station is out of reach with no cached route; AIDestApproach steers movement when active.
        if (AIBrain.IsDestApproachExhausted(chosenSt.where))
        {
            box.BlockedNow = true;
            box.BlockedKind = StepWhy.Stalled;
            box.MoveBlocked = true;
            box.BlockedWhy = $"정비 시설 {chosenSt.where}까지 갈 길을 찾지 못함";
            box.RelatedItems = new List<string> { Facility(goal.mode).ToString() };
        }
    }

    // Probe for AIDestApproach("maintenance"): advances this goal's queue by the same rules as Load; read failures are not counted.
    internal static DestApproachProbe ProbeDestApproach(
        World world, Entity player, AIObservation observation, AIGoal goal,
        string stickyTargetKey, Func<string, bool> isExhausted)
    {
        var p = new DestApproachProbe();
        if (goal == null || !goal.IsReal || goal.byCode || goal.kind != GoalKind.Maintenance || goal.mode == "recover")
            return p;

        bool preOk = PreCheckGoalAction(world, player, goal,
            out _, out _, out _, out bool postedWaiting, out bool upgradePendingHold, out _,
            out bool allSkippedFull, out bool readFailed, out _, out _, countReadFailure: false);
        if (!preOk || postedWaiting || upgradePendingHold || allSkippedFull || readFailed)
            return p;

        var s = Sync(world, player);
        if (goal.mode == "upgrade" && s.Pending != null && s.Pending.Upgraded && SameOriginalGoal(s.Pending))
            return p;
        if (AIMaintenanceRules.InPlace(goal.mode) && s.RepairGoal != null && s.RepairGoal.IsCompleted)
            return p;
        if (goal.mode == "salvage" && EndedFor(s, SalvageGoal()) != null)
            return p;
        if (goal.mode == "salvage" && s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision)
        {
            if (s.SalvageGoal.IsCompleted) return p;
            if (s.SalvageGoal.FromUnused && s.SalvageGoal.Phase == UnusedSalvagePhase.Loading && s.Salvage == null) return p;
        }

        var obs = observation ?? AIObservation.Take(world, player, false);
        string effectiveWhere = goal.where ?? "";
        if (goal.mode == "salvage" && s.Salvage != null && s.Salvage.PutConfirmed && s.Salvage.PostedKind == "put")
            effectiveWhere = s.Salvage.Request.Where;

        var known = KnownStationsFor(world, player, goal.mode);
        if (known.Count == 0) return p;

        var options = new List<MaintStationOption>(known.Count);
        var routes = new List<(int2 stand, TunnelPlan route, string routeWhy)>(known.Count);
        BuildStationOptions(world, player, obs.pos, known, isExhausted, null, options, routes);

        string pinned = !string.IsNullOrEmpty(stickyTargetKey)
            ? stickyTargetKey
            : (s.RepairGoal != null && s.RepairGoal.GoalRev == AIGoals.GoalRevision ? (s.RepairGoal.PinnedWhere ?? "")
                : (s.SalvageGoal != null && s.SalvageGoal.GoalRev == AIGoals.GoalRevision ? (s.SalvageGoal.PinnedWhere ?? "") : ""));
        int pickedIdx = AIMaintenanceScript.ChooseMaintenanceStation(options, effectiveWhere, pinned, out bool directNamed, out bool hasAlt);
        if (pickedIdx < 0) return p;

        var opt = options[pickedIdx];
        p.Eligible = true;
        p.DirectNamed = directNamed;
        p.HasAlternative = hasAlt;
        p.CanActNow = opt.CanActNow;
        p.RouteSteps = opt.CanActNow ? 0 : opt.RouteSteps;
        p.X = opt.X;
        p.Y = opt.Y;
        p.Prefix = "정비 시설 접근";
        p.TargetLabel = opt.Where;
        p.TargetKey = opt.Where;
        p.RouteWhy = routes[pickedIdx].routeWhy;
        p.StationId = Facility(goal.mode).ToString();
        p.WalkOnly = false;
        return p;
    }
}
