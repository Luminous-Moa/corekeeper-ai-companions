// AICraft — crafting for the AI body. Report: work/2026-11/2026-11-04-기본-제작.md (session 코어키퍼-AI-캐릭터).
//
// How the game crafts (decompile): the client's crafting UI builds Create.Craft(objectID, amount, 0, player, station)
// (Inventory/Create.cs:350, InventoryHandler.cs:222) and queues it as UIInputAction.Craft; on the server
// TriggerUIActionsSystem (:207-218) adds it to the CraftBuffer singleton, InventoryUpdateSystem (:411-444) takes the
// player inventory + chests near the station and calls InventoryUtility.Craft (:1709), which checks materials only
// (CanCraft :1605). Range and "this station makes this item" are checked by the client UI, not by the server.
//
// The client sends it as UIInputActionDataRPC (SendClientInputSystem.cs:225); the server's
// ReceiveUIInputActionsRPCSystem (:136-147) appends it to the player's UIActionBuffer. The mod appends the same
// UIActionBuffer entry for the AI on the server (the thin client has no ghosts to name entities in an RPC)
// (player = AI, main inventory = AI, crafting entity = the station), after checking what the client UI would check:
// the AI stands next to the station (within StationRange tiles), the station's recipe list (CanCraftObjectsBuffer)
// has the item, the materials are in the AI's bag plus the chests the server will use (ObjectInfo.requiredObjectsToCraft).
// The result is judged by the actual inventory change.
// Chests (2026-11-08 user decision "상자는 모두 공용으로 쓰게 해. 호스트 상자도 마찬가지고."): the server's Craft takes
// materials from the player's inventory and then from up to 20 chests (any entity with InventoryAutoTransferEnabledCD)
// within 10 tiles of the crafting entity, nearest first (InventoryUpdateSystem :425-431,
// InventoryUtility.GetNearbyChestsForCraftingByDistance -> GetNearbyChestsByDistance(10f, 20)), whoever placed them, and
// the client's crafting UI counts the same chests (CraftingHandler.GetNearbyChests). CraftChests mirrors that set; the
// game measures from the chest collider (OverlapSphere hit distance), the mod from the chest's position (추정: within a
// fraction of a tile at the 10-tile edge).
using System;
using System.Collections.Generic;
using Inventory;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// A request-time recipe, not a later lookup by item. All quantities are in game units.
public sealed class AICraftSelection
{
    public Entity Station;
    public ObjectID Item;
    public CanCraftObjectsBuffer Recipe;
    public int RecipeIndex, BaseOutput, Calls, CraftAmount, ExpectedOutput, RequestedOutput;
    public string Where, Key, NormalizedKey, ShortageShape;
    public readonly List<(ObjectID id, int need)> Costs = new List<(ObjectID, int)>();
    public readonly Dictionary<int, ContainedObjectsBuffer> Materials = new Dictionary<int, ContainedObjectsBuffer>();
    // materials of the same kinds in the chests the server's Craft will use (AICraft.CraftChests), checked for staleness
    public readonly Dictionary<(Entity chest, int slot), ContainedObjectsBuffer> ChestMaterials = new Dictionary<(Entity chest, int slot), ContainedObjectsBuffer>();
    public readonly List<string> ChestUse = new List<string>();
    public int ChestCount;
    // 공용생활 M4: per cost, what the bag and the chests beside the button hold (as ReadRecipe counted them) — the draw check reads it
    public readonly List<(ObjectID id, int need, long bag, long chests)> Have = new List<(ObjectID, int, long, long)>();
}

public static class AICraft
{
    public const float StationRange = 2.0f;

    public static bool ParseItem(string text, out ObjectID item)
    {
        string id = (text ?? "").Split('#')[0];
        return Enum.TryParse(id, true, out item) && item != ObjectID.None;
    }
    private static string StationId(Station station) => AIPlaces.ObjectId("station", station.id.ToString(), AIBody.TileOf(station.pos).x, AIBody.TileOf(station.pos).y);
    private static bool Manual(World world, Entity entity) => world.EntityManager.HasComponent<CraftingCD>(entity) && ManualType(world.EntityManager.GetComponentData<CraftingCD>(entity).craftingType) && IsBossStatueActivated(world, entity);
    // A craft button station: not a process auto crafter (furnace, pot, extractor...) and not cattle (a cow's "recipe" is
    // its milk, gathered from the animal, not a crafting station's button).
    private static bool ManualType(CraftingType type) => !CraftingCD.IsProcessAutoCrafter(type) && type != CraftingType.Cattle;

    // Identifies cattle entities that carry crafting components for animal products rather than crafting stations.
    internal static bool IsCattleEntity(EntityManager em, Entity entity)
    {
        if (entity == Entity.Null) return false;
        return em.HasComponent<CattleCD>(entity)
            || (em.HasComponent<CraftingCD>(entity) && em.GetComponentData<CraftingCD>(entity).craftingType == CraftingType.Cattle);
    }

    // Identifies early core boss statues that require crystal insertion before crafting is allowed.
    internal static bool IsBossStatueEntity(EntityManager em, Entity entity)
    {
        if (entity == Entity.Null) return false;
        return em.HasComponent<BossStatueCD>(entity)
            || (em.HasComponent<CraftingCD>(entity) && em.GetComponentData<CraftingCD>(entity).craftingType == CraftingType.BossStatue);
    }

    // Returns true for non-boss-statue entities and for boss statues activated by a crystal.
    internal static bool IsBossStatueActivated(World server, Entity entity)
    {
        if (entity == Entity.Null) return true;
        if (server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        if (!em.Exists(entity)) return false;
        if (!IsBossStatueEntity(em, entity)) return true;
        if (em.HasComponent<BossStatueCD>(entity) && em.GetComponentData<BossStatueCD>(entity).hasCrystal) return true;
        if (em.HasBuffer<ContainedObjectsBuffer>(entity))
        {
            var buf = em.GetBuffer<ContainedObjectsBuffer>(entity, true);
            if (buf.Length > 0 && buf[0].objectID != ObjectID.None) return true;
        }
        return false;
    }

    private static readonly Dictionary<ObjectID, bool> _prefabBossStatue = new Dictionary<ObjectID, bool>();
    private static readonly Dictionary<ObjectID, bool> _prefabManual = new Dictionary<ObjectID, bool>();
    private static readonly Dictionary<ObjectID, bool> _prefabCattle = new Dictionary<ObjectID, bool>();

    private static bool TryReadPrefabKind(World server, ObjectID station, out bool manual, out bool bossStatue, out bool cattle)
    {
        manual = false;
        bossStatue = false;
        cattle = false;
        if (server == null || !server.IsCreated || station == ObjectID.None) return false;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(station, bank, 0);
                if (prefab == Entity.Null || !em.Exists(prefab)) return false;
                cattle = IsCattleEntity(em, prefab);
                manual = !cattle && em.HasComponent<CraftingCD>(prefab) && ManualType(em.GetComponentData<CraftingCD>(prefab).craftingType);
                bossStatue = IsBossStatueEntity(em, prefab);
                _prefabManual[station] = manual;
                _prefabBossStatue[station] = bossStatue;
                _prefabCattle[station] = cattle;
                return true;
            }
        }
        catch { return false; }
    }

    internal static bool TryIsCattlePrefab(World server, ObjectID id, out bool isCattle)
    {
        isCattle = false;
        if (id == ObjectID.None) return true;
        if (_prefabCattle.TryGetValue(id, out isCattle)) return true;
        return TryReadPrefabKind(server, id, out _, out _, out isCattle);
    }

    internal static bool IsCattlePrefab(World server, ObjectID id)
        => TryIsCattlePrefab(server, id, out bool cattle) && cattle;

    internal static bool PrefabNeedsBossStatueActivation(World server, ObjectID station)
    {
        if (_prefabBossStatue.TryGetValue(station, out bool needs)) return needs;
        return TryReadPrefabKind(server, station, out _, out needs, out _) && needs;
    }

    // Checks activation for a boss statue kind (optionally at a specific tile) in the server world.
    internal static bool IsBossStatueKindActivated(World server, ObjectID station, int2? tile = null)
    {
        if (!PrefabNeedsBossStatueActivation(server, station)) return true;
        if (server == null || !server.IsCreated) return false;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<BossStatueCD>(), ComponentType.ReadOnly<ObjectDataCD>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            }))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in ents)
                {
                    if (em.GetComponentData<ObjectDataCD>(e).objectID != station) continue;
                    if (tile.HasValue)
                    {
                        if (em.HasComponent<LocalTransform>(e) && math.all(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position) == tile.Value))
                            return IsBossStatueActivated(server, e);
                    }
                    else if (IsBossStatueActivated(server, e))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        catch { return false; }
    }

    internal static bool IsBossStatueRecipesOpen(World server, ObjectID station) => IsBossStatueKindActivated(server, station);

    // Read-only check for whether an activated boss statue of the given kind stands at the given tile.
    internal static bool IsActiveBossStatueAt(World server, ObjectID station, int2 tile)
    {
        if (station == ObjectID.None || server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<BossStatueCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            Options = EntityQueryOptions.IncludeDisabledEntities
        }))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (em.GetComponentData<ObjectDataCD>(e).objectID != station) continue;
                if (!math.all(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position) == tile)) continue;
                if (IsBossStatueActivated(server, e)) return true;
            }
        }
        return false;
    }

    // Read-only check for whether an item is only offered by inactive boss statues (not craftable by hand or an active statue).
    internal static bool IsLockedByInactiveBossStatue(World server, Entity player, ObjectID item)
    {
        if (item == ObjectID.None || server == null || !server.IsCreated) return false;
        if (player != Entity.Null)
        {
            var hand = HandRecipes(server, player);
            for (int i = 0; i < hand.Count; i++) if (hand[i] == item) return false;
        }
        var em = server.EntityManager;
        bool hasInactive = false;
        using (var q = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<BossStatueCD>(), ComponentType.ReadOnly<CanCraftObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>() },
            Options = EntityQueryOptions.IncludeDisabledEntities
        }))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                var recipes = em.GetBuffer<CanCraftObjectsBuffer>(e, true);
                bool hasItem = false;
                for (int i = 0; i < recipes.Length; i++)
                {
                    if (recipes[i].objectID == item) { hasItem = true; break; }
                }
                if (!hasItem) continue;
                if (IsBossStatueActivated(server, e)) return false;
                hasInactive = true;
            }
        }
        return hasInactive;
    }

    private static bool PrefabManualKind(World server, ObjectID station)
    {
        if (_prefabManual.TryGetValue(station, out bool manual)) return manual;
        return TryReadPrefabKind(server, station, out manual, out _, out _) && manual;
    }

    // Checks whether a station prefab is a manual button station; boss statues also require activation.
    public static bool PrefabManual(World server, ObjectID station)
        => PrefabManualKind(server, station) && IsBossStatueKindActivated(server, station);
    // ---- craft chests (shared policy: every chest counts, the host's and other characters' too; see the header)
    // 공용 검수 impl-5-share-review 6-5 3 (impl-6): one constant — the shared side's NearShared (AISmeltRules.ChestRange) and the craft
    // button's chests split the near chests the same way (the server's GetNearbyChestsByDistance 10f for every recipe button)
    public const float CraftChestRange = AISmeltRules.ChestRange;
    public const int CraftChestMax = 20;
    public static List<Entity> CraftChests(World server, Entity player, Entity station)
    {
        var res = new List<(Entity e, float d)>();
        var em = server.EntityManager;
        Entity at = station == Entity.Null ? player : station;
        if (!em.HasComponent<LocalTransform>(at)) return new List<Entity>();
        float3 centre = em.GetComponentData<LocalTransform>(at).Position;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                // 검수 작은 것 3 (smelt): never the station itself — were it an InventoryAutoTransferEnabledCD entity, the server
                // would list it first (distance 0) and FindAndMoveTo would move its own input slot onto itself, and here its
                // input would be counted again as a chest's material (whether the component is on station prefabs is asset data)
                if (e == player || e == station || em.HasComponent<PlayerGhost>(e) || !em.HasBuffer<ContainedObjectsBuffer>(e) || !em.HasBuffer<InventoryBuffer>(e)) continue;
                float d = math.distance(centre.xz, em.GetComponentData<LocalTransform>(e).Position.xz);
                if (d <= CraftChestRange) res.Add((e, d));
            }
        }
        res.Sort((a, b) => a.d.CompareTo(b.d));
        if (res.Count > CraftChestMax) res.RemoveRange(CraftChestMax, res.Count - CraftChestMax);
        return res.ConvertAll(x => x.e);
    }
    private static IEnumerable<(Entity chest, int slot, ContainedObjectsBuffer item)> ChestItems(World server, List<Entity> chests, ObjectID id)
    {
        var em = server.EntityManager;
        foreach (var chest in chests)
        {
            var inv = em.GetBuffer<InventoryBuffer>(chest, true);
            var buf = em.GetBuffer<ContainedObjectsBuffer>(chest, true);
            if (inv.Length == 0) continue;
            for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size && i < buf.Length; i++)
                if (buf[i].objectID == id && buf[i].objectID != ObjectID.None) yield return (chest, i, buf[i]);
        }
    }
    // The player's part of a craft cost: InventoryUtility.Craft → ConsumeObject walks the player's whole buffer in index
    // order (main, pouches and the rest), any variation, before the chests.
    internal static IEnumerable<(int slot, ContainedObjectsBuffer item)> PlayerItems(World server, Entity player, ObjectID id)
    {
        var em = server.EntityManager;
        if (id == ObjectID.None || !em.HasBuffer<ContainedObjectsBuffer>(player)) yield break;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        for (int i = 0; i < buf.Length; i++) if (buf[i].objectID == id) yield return (i, buf[i]);
    }
    // The chests' part only (AISmelt: the recipe button of an auto process station uses the same chests, 2026-11-09).
    public static int ChestMaterialCount(World server, Entity player, Entity station, ObjectID id)
    {
        long n = 0;
        foreach (var x in ChestItems(server, CraftChests(server, player, station), id)) n += AIInventory.Quantity(x.item);
        return (int)Math.Min(int.MaxValue, n);
    }

    // The places where `wanted` can be crafted: the hand, manual stations in view, remembered and base stations out of view.
    // usable false: the place makes it but not by the craft button (an auto process station); the text says why.
    internal static List<(string id, bool usable, string text)> CraftPlaces(World world, Entity player, AIObservation observation, ObjectID wanted)
    {
        var stations = StationsInView(world, player);
        var result = new List<(string id, bool usable, string text)>();
        if (HandRecipes(world, player).Contains(wanted)) result.Add(("hand", true, $"손에서 {wanted} 만들기"));
        var inView = new HashSet<string>();
        foreach (var station in stations)
        {
            string id = StationId(station); inView.Add(id);
            if (!station.recipes.Contains(wanted)) continue;
            if (!Manual(world, station.entity)) { result.Add((id, false, $"{id}: 자동 가공 시설은 일반 제작 실행 범위 밖")); continue; }
            result.Add((id, true, $"{id} — 현재 관측, 거리 {station.dist:F1}칸"));
        }
        foreach (var station in KnownMemoryAndBaseStations(observation.pos))
        {
            string id = AIPlaces.ObjectId("station", station.id.ToString(), station.tile.x, station.tile.y);
            if (inView.Contains(id) || !PrefabRecipes(world, station.id).Contains(wanted)) continue;
            if (!IsBossStatueKindActivated(world, station.id, station.tile)) continue;
            // F4 (review-20261108-late): a remembered auto process station is said (reason and log), not skipped silently
            if (!PrefabManualKind(world, station.id))
            {
                NoExact(wanted.ToString(), id, "화면 밖 기억한 자동 가공 시설 — craft 범위 밖(smelt put·take로)");
                result.Add((id, false, $"{id}: 화면 밖 기억한 자동 가공 시설 — craft 범위 밖, smelt put(넣기)·take(꺼내기)로 얻음"));
                continue;
            }
            result.Add((id, true, $"{id} — 화면 밖, {AIMemory.Ago(station.seenUnix)}에 마지막 관측; 현재 레시피/상태 모름. 가서 확인"));
        }
        return result;
    }

    // 2026-11-08 (CopperBar craft never offered, live 22:4x): every reason ExactCandidate / ReadRecipe gives no option is
    // kept (LastExactWhy, for the preparation note) and logged once per (item, where, reason) — "BRAIN: craft exact …".
    public static string LastExactWhy = "";
    private static readonly HashSet<string> _exactLogged = new HashSet<string>();
    private static AICandidate NoExact(string item, string where, string why)
    {
        LastExactWhy = why;
        // 검수 작은 것 3: the key leaves out the numbers of the reason ("CopperOre 3/4" -> "CopperOre #/#": a new line only when the
        // reason itself changes, not each time gathering moves a count) and names the character (one set for all AIs)
        string k = (AIAgent.Cur?.Name ?? "") + "|" + item + "|" + where + "|" + System.Text.RegularExpressions.Regex.Replace(why ?? "", "[0-9]+", "#");
        if (_exactLogged.Add(k)) { if (_exactLogged.Count > 256) _exactLogged.Clear(); AIPlayerSpikeMod.Log($"BRAIN: craft exact {item} at {where}: no option — {why}"); }
        return null;
    }
    public static string StationTypeText(World world, Entity e)
    {
        var em = world.EntityManager;
        if (!em.Exists(e) || !em.HasComponent<CraftingCD>(e)) return "CraftingCD 없음";
        var t = em.GetComponentData<CraftingCD>(e).craftingType;
        return $"CraftingType {t}{(CraftingCD.IsProcessAutoCrafter(t) ? "(자동 가공으로 봄)" : "")}";
    }

    // 가방상자 실기2 [5] (dev-58 need2: four round trips between two workbenches, Wood 0/4 known all along): the walk to a
    // remembered out-of-view station says what is already known — the bag's materials short for one craft there, and which
    // of them remembered chests hold. 검수 1 지적 4: counted for one craft call (the recipe's cost; the output amount and what
    // the goal already made are not known for a station out of view), so a shortage said is a sure one; no "take" choice is
    // named (whether one is offered is the base candidates' rule). TakeFirstWalks: the walks for which a missing material is
    // in a remembered chest away from that station (AIBrain puts the walk after the goal's other options then).
    public static readonly HashSet<string> TakeFirstWalks = new HashSet<string>();
    public static string RememberedMaterialFacts(World world, Entity player, ObjectID item, int2 stationTile, out bool takeFirst, ObjectID stationId = ObjectID.None)
    {
        takeFirst = false;
        var m = RememberedUnitMaterials(world, player, item, stationTile, stationId);
        if (m.Count == 0 || HasMaterials(m)) return "";
        var held = new List<string>();
        var chests = AIBase.KnownChests();   // 기지 자원 동기화 #9
        foreach (var x in m)
        {
            if (x.have >= x.need) continue;
            int near = 0, away = 0;
            foreach (var c in chests)
            {
                if (c.openedUnix == 0 || c.items == null || !c.items.TryGetValue(x.id, out int n) || n <= 0) continue;
                if (math.distance((float2)c.tile, (float2)stationTile) <= CraftChestRange) near++; else away++;
            }
            if (near > 0) held.Add($"{x.id}는 그 제작대 {CraftChestRange:F0}칸 안 기억한 상자 {near}곳에 있음");
            if (away > 0) { held.Add($"{x.id}는 기억한 상자 {away}곳에 있음"); if (near == 0) takeFirst = true; }
        }
        return $"; 가방 재료 모자람(1번 만들기 기준): {MaterialsText(m.FindAll(x => x.have < x.need))} — 그 제작대 {CraftChestRange:F0}칸 안 상자에 없으면 거기서도 못 만듦{(held.Count > 0 ? "; " + string.Join("; ", held) : "")}";
    }

    public static AICandidate ExactCandidate(World world, Entity player, AIObservation observation, string currentKey, LifeSelection selection)
        => ExactCandidate(world, player, observation, currentKey, selection, out _);

    internal static AICandidate ExactCandidate(World world, Entity player, AIObservation observation, string currentKey, LifeSelection selection, out bool noWay)
    {
        noWay = false;
        string itemText = selection?.Item ?? "?", whereText = selection?.Where ?? "?";
        if (AILife.RequestSatisfied(selection)) return NoExact(itemText, whereText, "요청량이 이미 충족됨");
        if (!ParseItem(selection.Item, out ObjectID item)) return NoExact(itemText, whereText, "품목을 알 수 없음");
        if (string.IsNullOrEmpty(selection.Where)) return NoExact(itemText, whereText, "where 없음");
        if (observation == null) observation = AIObservation.Take(world, player, false);
        Entity at = Entity.Null; string label = selection.Where;
        Station visibleStation = null;
        if (selection.Where != "hand")
        {
            var inView = StationsInView(world, player);
            var station = inView.Find(s => StationId(s) == selection.Where);
            if (station == null)
            {
                var memNotes = new List<string>();
                foreach (var memory in KnownMemoryAndBaseStations(observation.pos))
                {
                    string mid = AIPlaces.ObjectId("station", memory.id.ToString(), memory.tile.x, memory.tile.y);
                    if (mid != selection.Where) continue;
                    if (!PrefabRecipes(world, memory.id).Contains(item)) { memNotes.Add($"기억한 {mid}: 레시피에 {item} 없음"); continue; }
                    if (!IsBossStatueKindActivated(world, memory.id, memory.tile)) { memNotes.Add($"기억한 {mid}: 미활성화 보스 석상"); continue; }
                    if (!PrefabManualKind(world, memory.id)) { memNotes.Add($"기억한 {mid}: 자동 가공 시설로 봄(제작 버튼 아님)"); continue; }
                    if (IsMaterialShortAt(world, player, item, memory.tile, mid, memory.id))
                        return NoExact(itemText, whereText, $"기억한 {mid} 10칸 안 재료 부족");
                    if (!TryApproachPlan(world, player, memory, out int2 stand, out _, out _)) { noWay = true; return NoExact(itemText, whereText, $"기억한 {mid}로 가는 길 없음"); }
                    RememberedMaterialFacts(world, player, item, memory.tile, out bool takeFirst, memory.id);
                    var walk = AIApproach.WalkCandidate(stand, $"기억한 제작대 {memory.id}", false, WalkTargetKind.CraftStation);
                    walk.craftWalk = CraftRole.CheckWalk;
                    if (takeFirst) TakeFirstWalks.Add(walk.key); else TakeFirstWalks.Remove(walk.key);
                    walk.life = selection.Copy(); return walk;
                }
                // the key comparison: which station ids the view gives (a tile / format difference shows here)
                var seen = inView.ConvertAll(s => $"{StationId(s)}[{StationTypeText(world, s.entity)}]");
                return NoExact(itemText, whereText, $"보이는 제작대 중 {selection.Where}와 같은 것 없음(보이는 제작대: {(seen.Count == 0 ? "없음" : string.Join(", ", seen))}){(memNotes.Count > 0 ? "; " + string.Join("; ", memNotes) : "; 같은 id의 기억한 제작대 없음")}");
            }
            at = station.entity;
            visibleStation = station;
        }
        int requested = selection.RequestedCount > 0 ? selection.RequestedCount : 1;
        if (selection.MatchesGoal && selection.Goal is AIGoal goal && ReferenceEquals(goal, AIGoals.Goal) && goal.kind == GoalKind.Craft && goal.count > 0)
        {
            // 목표 수 규칙: the step's need by its count_is (AIGoalCount.NeedToAdd), the same count as its completion
            AIGoals.StepProgress(world, player, out var gcHave, out long gcGot, out _, out _);
            int mainRemaining = AIGoalCount.NeedToAdd(goal.countIs, goal.count, gcHave?.Total ?? 0, gcGot);
            if (mainRemaining == 0) return NoExact(itemText, whereText, "가방 수량으로 남은 요청 0");
            requested = math.min(requested, mainRemaining);
        }
        if (!ReadRecipe(world, player, at, item, requested, out var recipe, out string recipeWhy)) return NoExact(itemText, whereText, recipeWhy);
        // 공용 검수 impl-2 B-2: the button draws the bag first — with another's share in my bag, only the calls the bag's free part
        // makes are pressed (the recipe read again for them); none: deposit first (AIShare.DepositFirst marks it for the plan queue)
        int calls = DepositFirstCalls(recipe, out string depFirst);
        if (calls <= 0 && depFirst != null) return NoExact(itemText, whereText, depFirst);
        if (calls < recipe.Calls)
        {
            int was = recipe.Calls;
            if (!ReadRecipe(world, player, at, item, calls * recipe.BaseOutput, out recipe, out recipeWhy)) return NoExact(itemText, whereText, recipeWhy);
            if (_depFirstSaid.Add($"{AIAgent.Cur.Name}|{item}|{was}|{recipe.Calls}")) { if (_depFirstSaid.Count > 128) _depFirstSaid.Clear(); AIPlayerSpikeMod.Log($"BRAIN: craft {item}: {recipe.Calls} of {was} calls offered — the bag's free part only (another's share in the bag; the button draws the bag first)"); }
        }
        // 공용생활 M4 (design.md 1-8, §11 N-2): the button would draw another plan's share from the chests beside it — not offered
        string drawShort = ShareDrawShort(world, player, recipe);
        if (drawShort != null) return NoExact(itemText, whereText, drawShort);
        if (visibleStation != null)
        {
            var stile = AIBody.TileOf(visibleStation.pos);
            if (!CanReachVisibleStationWalkOnly(world, player, visibleStation.id, stile))
            {
                if (!TryApproachPlan(world, player, new AIMemory.Station { id = visibleStation.id, tile = stile }, out int2 stand, out _, out string rejectWhy))
                {
                    noWay = true;
                    return NoExact(itemText, whereText, $"보이는 {label}로 가는 길 없음({rejectWhy})");
                }
                LastExactWhy = "";
                var walk = AIApproach.WalkCandidate(stand, $"제작대 {visibleStation.id}", false, WalkTargetKind.CraftStation);
                walk.craftWalk = CraftRole.CheckWalk;
                TakeFirstWalks.Remove(walk.key);
                walk.life = selection.Copy();
                return walk;
            }
        }
        LastExactWhy = "";
        string key = recipe.Key;
        var binding = selection.Copy(); binding.RequestedCount = requested; binding.OfferedCount = recipe.ExpectedOutput;
        return new AICandidate { kind = "craft", key = key, itemId = item, itemCount = recipe.CraftAmount, entity = at, targetLabel = label, craft = recipe, life = binding, progress = selection.MatchesGoal };
    }

    private static bool SameRecipe(CanCraftObjectsBuffer a, CanCraftObjectsBuffer b) => a.objectID == b.objectID && a.amount == b.amount && a.entityAmountToConsume == b.entityAmountToConsume && a.allowCraftingNone == b.allowCraftingNone && a.craftingTimeOverride == b.craftingTimeOverride;

    // Read-only check of whether a station prefab is a manual crafting station (activated at tile if boss statue) that makes item.
    internal static bool PrefabCanManualCraftReadOnly(World server, ObjectID station, int2 tile, ObjectID item)
    {
        if (server == null || !server.IsCreated || station == ObjectID.None || item == ObjectID.None) return false;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(station, bank, 0);
                if (prefab == Entity.Null || IsCattleEntity(em, prefab) || !em.HasComponent<CraftingCD>(prefab)) return false;
                if (!ManualType(em.GetComponentData<CraftingCD>(prefab).craftingType)) return false;
                if (IsBossStatueEntity(em, prefab) && !IsActiveBossStatueAt(server, station, tile)) return false;
                if (!em.HasBuffer<CanCraftObjectsBuffer>(prefab)) return false;
                var b = em.GetBuffer<CanCraftObjectsBuffer>(prefab, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID == item) return true;
            }
        }
        catch { }
        return false;
    }

    internal struct ButtonCostContext
    {
        public bool Valid;
        public BlobAssetReference<PugDatabase.PugDatabaseBank> Bank;
        public float AnvilDiscountRatio;
    }

    // Reads the database bank and player anvil/salvage discount once per report so recipe cost lookups avoid repeated queries and chest scans.
    internal static ButtonCostContext CaptureButtonCostContext(World world, Entity player)
    {
        var ctx = new ButtonCostContext();
        if (world == null || !world.IsCreated) return ctx;
        var em = world.EntityManager;
        if (!em.Exists(player)) return ctx;
        try
        {
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (query.CalculateEntityCount() != 1) return ctx;
                ctx.Bank = query.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                if (!ctx.Bank.IsCreated) return ctx;
                ctx.AnvilDiscountRatio = EntityUtility.GetConditionValue(ConditionID.ReducedAnvilEquipmentCosts, player, world) / 100f;
                ctx.Valid = true;
            }
        }
        catch { ctx.Valid = false; }
        return ctx;
    }

    // Shared one-call button recipe cost calculation for live stations and remembered station prefabs.
    private static bool TryUnitButtonCostsCore(EntityManager em, Entity stationOrPrefab, ObjectID item, in ButtonCostContext ctx, out int baseOutput, out List<(ObjectID id, int need)> costs, ObjectID stationIdOverride = ObjectID.None)
    {
        baseOutput = 1;
        costs = null;
        if (!em.HasBuffer<CanCraftObjectsBuffer>(stationOrPrefab)) return false;
        var recipes = em.GetBuffer<CanCraftObjectsBuffer>(stationOrPrefab, true);
        int index = -1;
        for (int i = 0; i < recipes.Length; i++) if (recipes[i].objectID == item) { index = i; break; }
        if (index < 0 || recipes[index].amount <= 0 || recipes[index].entityAmountToConsume != 0) return false;
        try
        {
            ref var info = ref PugDatabase.GetEntityObjectInfo(item, ctx.Bank);
            if (info.CraftingSettings.canOnlyUseAnyMaterialsWithTag != ObjectCategoryTag.None || CraftSupport.OutputUnknown(info.isStackable, info.initialAmount)) return false;
            int outCount = info.isStackable ? checked(info.initialAmount * recipes[index].amount) : 1;
            if (outCount <= 0 || (info.isStackable && outCount > 9999)) return false;
            float multiplier = 1f;
            if (em.HasComponent<AnvilCD>(stationOrPrefab)
                || stationIdOverride == ObjectID.SalvageAndRepairStation
                || em.HasComponent<ObjectDataCD>(stationOrPrefab) && em.GetComponentData<ObjectDataCD>(stationOrPrefab).objectID == ObjectID.SalvageAndRepairStation)
                multiplier -= ctx.AnvilDiscountRatio;
            ref var reqs = ref PugDatabase.GetRequiredObjectsToCraft(item, ctx.Bank);
            if (reqs.Length == 0) return false;
            var list = new List<(ObjectID id, int need)>(reqs.Length);
            int recipeAmt = recipes[index].amount;
            for (int i = 0; i < reqs.Length; i++)
            {
                double rounded = math.round(reqs[i].amount * multiplier);
                if (rounded < 0 || rounded > int.MaxValue || double.IsNaN(rounded)) return false;
                int need = checked((int)rounded * recipeAmt);
                if (need < 0) return false;
                list.Add((reqs[i].objectID, need));
            }
            baseOutput = Math.Max(1, outCount);
            costs = list;
            return true;
        }
        catch { return false; }
    }

    // Reads one-call button recipe costs (including recipe amount multiplier and anvil/salvage cost reduction) without scanning bags or chests.
    internal static bool TryUnitButtonCosts(World world, Entity player, Entity selectedStation, ObjectID item, in ButtonCostContext ctx, out int baseOutput, out List<(ObjectID id, int need)> costs)
    {
        baseOutput = 1;
        costs = null;
        if (!ctx.Valid || !ctx.Bank.IsCreated || world == null || !world.IsCreated) return false;
        var em = world.EntityManager;
        Entity station = selectedStation == Entity.Null ? player : selectedStation;
        if (!em.Exists(station)) return false;
        if (station != player && !IsBossStatueActivated(world, station)) return false;
        if (!Manual(world, station)) return false;
        return TryUnitButtonCostsCore(em, station, item, in ctx, out baseOutput, out costs);
    }

    // Reads one-call button recipe costs from a known station prefab when the station is out of view.
    internal static bool TryPrefabUnitButtonCosts(World server, Entity player, ObjectID stationId, int2 tile, ObjectID item, in ButtonCostContext ctx, out int baseOutput, out List<(ObjectID id, int need)> costs)
    {
        baseOutput = 1;
        costs = null;
        if (!ctx.Valid || !ctx.Bank.IsCreated || server == null || !server.IsCreated || stationId == ObjectID.None || item == ObjectID.None) return false;
        try
        {
            var em = server.EntityManager;
            Entity prefab = PugDatabase.GetPrimaryPrefabEntity(stationId, ctx.Bank, 0);
            if (prefab == Entity.Null || IsCattleEntity(em, prefab) || !em.HasComponent<CraftingCD>(prefab)) return false;
            if (!ManualType(em.GetComponentData<CraftingCD>(prefab).craftingType)) return false;
            if (IsBossStatueEntity(em, prefab) && !IsActiveBossStatueAt(server, stationId, tile)) return false;
            return TryUnitButtonCostsCore(em, prefab, item, in ctx, out baseOutput, out costs, stationId);
        }
        catch { return false; }
    }

    public static bool ReadRecipe(World world, Entity player, Entity selectedStation, ObjectID item, int requested, out AICraftSelection result, out string why, bool rethrow = false)
    {
        result = null; why = "실제 제작 규칙 미확인"; var em = world.EntityManager;
        Entity station = selectedStation == Entity.Null ? player : selectedStation;
        if (!em.Exists(station)) { why = "제작대 엔티티가 없음"; return false; }
        if (station != player && !IsBossStatueActivated(world, station)) { why = "미활성화 보스 석상에서는 제작할 수 없음"; return false; }
        if (!Manual(world, station)) { why = $"자동 가공 시설로 봄(제작 버튼 아님): {StationTypeText(world, station)}"; return false; }
        if (!em.HasBuffer<CanCraftObjectsBuffer>(station)) { why = "제작대에 레시피 버퍼 없음"; return false; }
        if (station != player && (!em.HasComponent<LocalTransform>(station) || !AIVision.CanSee(AIBody.Pos(world, player), em.GetComponentData<LocalTransform>(station).Position.xz))) { why = "선택 제작대가 현재 관측되지 않음"; return false; }
        var recipes = em.GetBuffer<CanCraftObjectsBuffer>(station, true);
        int index = -1;
        for (int i = 0; i < recipes.Length; i++) if (recipes[i].objectID == item) { index = i; break; }
        if (index < 0 || recipes[index].amount <= 0 || recipes[index].entityAmountToConsume != 0) { why = "선택 레시피의 소비/출력 규칙 미확인"; return false; }
        try
        {
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (query.CalculateEntityCount() != 1) { why = "게임 데이터베이스를 읽지 못함"; return false; }
                var bank = query.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                ref var info = ref PugDatabase.GetEntityObjectInfo(item, bank);
                if (info.CraftingSettings.canOnlyUseAnyMaterialsWithTag != ObjectCategoryTag.None || CraftSupport.OutputUnknown(info.isStackable, info.initialAmount)) { why = "대체 재료 또는 출력 규칙 미확인"; return false; }
                int baseOutput = info.isStackable ? checked(info.initialAmount * recipes[index].amount) : 1;
                long desiredCalls = ((long)math.max(1, requested) + baseOutput - 1) / baseOutput;
                float multiplier = 1f;
                if (em.HasComponent<AnvilCD>(station) || em.HasComponent<ObjectDataCD>(station) && em.GetComponentData<ObjectDataCD>(station).objectID == ObjectID.SalvageAndRepairStation)
                    multiplier -= EntityUtility.GetConditionValue(ConditionID.ReducedAnvilEquipmentCosts, player, world) / 100f;
                ref var costs = ref PugDatabase.GetRequiredObjectsToCraft(item, bank);
                if (costs.Length == 0) { why = "소비 정보 없음"; return false; }
                var unitCosts = new List<(ObjectID id, int unitCost)>(costs.Length);
                long maxCalls = info.isStackable ? 9999L / baseOutput : 1L;
                maxCalls = Math.Min(maxCalls, int.MaxValue / (long)recipes[index].amount);
                for (int i = 0; i < costs.Length; i++)
                {
                    double rounded = math.round(costs[i].amount * multiplier);
                    if (rounded < 0 || rounded > int.MaxValue || double.IsNaN(rounded)) { why = "실제 소비량 규칙 미확인"; return false; }
                    int unitCost = (int)rounded;
                    unitCosts.Add((costs[i].objectID, unitCost));
                    long perCall = (long)unitCost * recipes[index].amount;
                    if (perCall > 0) maxCalls = Math.Min(maxCalls, int.MaxValue / perCall);
                }
                if (maxCalls < 1) { why = "레시피 한 회의 출력/소비가 정상 요청 공간을 넘음"; return false; }
                int calls = (int)Math.Min(desiredCalls, maxCalls);
                var snap = new AICraftSelection { Station = selectedStation, Item = item, Recipe = recipes[index], RecipeIndex = index, BaseOutput = baseOutput, Calls = calls, CraftAmount = checked(recipes[index].amount * calls), ExpectedOutput = info.isStackable ? checked(baseOutput * calls) : 1, RequestedOutput = math.max(1, requested) };
                var shortages = new List<string>();
                var shortageShapes = new List<string>();
                var chests = CraftChests(world, player, selectedStation);
                snap.ChestCount = chests.Count;
                for (int i = 0; i < unitCosts.Count; i++)
                {
                    ObjectID costId = unitCosts[i].id;
                    int need = checked(unitCosts[i].unitCost * snap.CraftAmount);
                    if (need < 0) { why = "실제 소비량 규칙 미확인"; return false; }
                    long bag = 0, inChests = 0; int left = need;
                    foreach (var x in PlayerItems(world, player, costId))
                    {
                        int q = AIInventory.Quantity(x.item); bag += q;
                        if (left > 0) { snap.Materials[x.slot] = x.item; left -= math.min(left, q); }
                    }
                    foreach (var x in ChestItems(world, chests, costId))
                    {
                        int q = AIInventory.Quantity(x.item); inChests += q;
                        if (left > 0) { snap.ChestMaterials[(x.chest, x.slot)] = x.item; left -= math.min(left, q); }
                    }
                    int have = (int)Math.Min(int.MaxValue, bag + inChests);
                    string nearLabel = selectedStation == Entity.Null ? AIStockScope.NearHandLabel : AIStockScope.NearCraftLabel;
                    if (have < need)
                    {
                        shortages.Add($"{costId} {have}/{need}(가방·파우치 {bag}, {nearLabel} {inChests}), {need - have}개 부족");
                        shortageShapes.Add($"{costId} #/#(가방·파우치 #, {nearLabel} #), #개 부족");
                    }
                    else if (bag < need) snap.ChestUse.Add($"{costId} {need - bag}");
                    snap.Costs.Add((costId, need));
                    snap.Have.Add((costId, need, bag, inChests));
                }
                // Metadata is a current game-rule observation even if the request cannot execute yet.
                // Prep consumes these exact costs; it must not multiply item count as though it were craft calls.
                result = snap;
                if (shortages.Count > 0) { why = "실제 재료 부족: " + string.Join(", ", shortages); snap.ShortageShape = "실제 재료 부족: " + string.Join(", ", shortageShapes); return false; }
                if (!em.HasComponent<CraftingCD>(player) || !AIInventory.Read(world, player, em.GetComponentData<CraftingCD>(player).outputSlotIndex, out var cursor)) { why = "커서 출력 칸 미확인"; return false; }
                if (cursor.objectID != ObjectID.None) { why = "커서 출력 공간 부족"; return false; }
                snap.Where = selectedStation == Entity.Null ? "hand" : AIPlaces.ObjectId("station", em.GetComponentData<ObjectDataCD>(station).objectID.ToString(), AIBody.TileOf(em.GetComponentData<LocalTransform>(station).Position).x, AIBody.TileOf(em.GetComponentData<LocalTransform>(station).Position).y);
                snap.Key = $"craft:{item}:v0:{station.Index}.{station.Version}:r{index}:{snap.CraftAmount}:{snap.BaseOutput}";
                snap.NormalizedKey = $"craft:{item}:v#:#:r#:#:#";
                result = snap; why = null; return true;
            }
        }
        catch (Exception e) { if (rethrow) throw; why = "레시피 규칙 미확인: " + e.Message; return false; }
    }
    // 공용생활 M4 (design.md 1-8, §11 N-2; share-design-craft-review R7 2-6): a press of this recipe would take from the chests beside
    // the button more than I may use there (others' claims and backed shares) — the words ("공용: … CopperBar 모자람 4(곁 상자 6 중
    // 남의 계획 몫으로 잡힌 수 4)"), else null (press). Bag = the bag less what I owe others. Only the items another member holds or
    // that I owe are checked (none: press as before); only with craftscript on.
    public const string ShareShortHead = "공용: 남의 계획 몫이라 쓰지 않음 — ";
    // impl-5-share-review S1 (공용 커밋 7): only the chests beside the button that are the shared base's board-known ones are
    // bounded — NearOutside = the rest (AIShare.NearShared at the station's tile; the hand: the character's tile)
    [ThreadStatic] internal static string LastShareShortShape;
    internal static string ShareDrawShort(World world, Entity player, AICraftSelection sel)
    {
        LastShareShortShape = null;
        if (sel == null || sel.Have.Count == 0) return null;
        try
        {
            var em = world.EntityManager;
            Entity at = sel.Station != Entity.Null && em.Exists(sel.Station) && em.HasComponent<LocalTransform>(sel.Station) ? sel.Station : player;
            var tile = AIBody.TileOf(em.GetComponentData<LocalTransform>(at).Position);
            var needs = new List<DrawNeed>();
            foreach (var h in sel.Have)
            {
                string item = h.id.ToString(); int owed = AIShare.OwedCount(item);
                if (owed <= 0 && !AIShare.HeldByOthers(item)) continue;
                int chests = (int)Math.Max(0L, Math.Min(int.MaxValue, h.chests));
                needs.Add(AIPlanShare.Need(item, h.need, h.bag, owed, chests, chests - AIShare.NearShared(item, tile.x, tile.y, chests)));
            }
            if (needs.Count == 0) return null;
            var s = AIShare.ChestDrawCheck(needs);
            if (s == null || s.Count == 0) return null;
            AIStepShort.Mark();
            LastShareShortShape = ShareShortHead + AIShareRules.DrawShortShape(s);
            return ShareShortHead + AIShareRules.DrawShortText(s);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("craft: share draw check failed (pressed as before)", e); return null; }
    }
    // C5 상자 기억 검수 M1: the same share check for a remembered station out of view (no recipe read: the costs, the bag and the
    // remembered / board counts beside it at its tile) — the near units another plan holds are not counted as mine, so the ① rules do
    // not walk to the station for them. have: (item, need, bag, chests beside it). null: nothing held by others there.
    internal static string ShareDrawShortAt(int2 tile, IList<(string item, int need, int bag, int chests)> have)
    {
        if (have == null || have.Count == 0) return null;
        try
        {
            var needs = new List<DrawNeed>();
            foreach (var h in have)
            {
                int owed = AIShare.OwedCount(h.item);
                if (owed <= 0 && !AIShare.HeldByOthers(h.item)) continue;
                needs.Add(AIPlanShare.Need(h.item, h.need, h.bag, owed, h.chests, h.chests - AIShare.NearShared(h.item, tile.x, tile.y, h.chests)));
            }
            if (needs.Count == 0) return null;
            var s = AIShare.ChestDrawCheck(needs);
            if (s == null || s.Count == 0) return null;
            AIStepShort.Mark();
            return ShareShortHead + AIShareRules.DrawShortText(s);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("craft: share draw check of a remembered station failed (counted as before)", e); return null; }
    }
    // 공용 검수 impl-2 B-2 (impl-3 'dev-3a가 할 것' 1): the craft button takes the bag first (then the chests beside it), so a press
    // whose need of a material reaches into another's share I carry (AIShare.MustDepositBeforeUse(item, need, bag), bag = the bag
    // before OwedCount is taken off) is cut to AIShareRules.ResultsBeforeDeposit(calls, per call, bag, OwedCount) calls (the least
    // over the materials). Returns those calls (sel.Calls: nothing reaches a share); why: the words when cut (null: not cut). None
    // left (0): AIShare.DepositFirst(item, why) when mark — the plan queue puts the owed deposit in front (AIPlanner.DepositFirst*).
    // craftscript off, nobody's share in my bag (alone) or any error: sel.Calls (as before).
    [ThreadStatic] internal static string LastDepositWhyShape;
    private static readonly HashSet<string> _depFirstSaid = new HashSet<string>(StringComparer.Ordinal);
    internal static int DepositFirstCalls(AICraftSelection sel, out string why, bool mark = true)
    {
        why = null; LastDepositWhyShape = null;
        if (sel == null || sel.Calls <= 0 || sel.Have.Count == 0) return sel?.Calls ?? 0;
        try
        {
            var costs = new List<(string item, int need, long bag, int owed)>();
            foreach (var h in sel.Have)
            {
                string item = h.id.ToString(); int bag = (int)Math.Max(0L, Math.Min(int.MaxValue, h.bag));
                costs.Add((item, h.need, h.bag, AIShare.MustDepositBeforeUse(item, h.need, bag) ? AIShare.OwedCount(item) : 0));
            }
            int calls = AIPlanShare.CraftCallsBeforeDeposit(sel.Calls, costs, out string cut);
            if (cut == null || calls >= sel.Calls) return sel.Calls;
            var c = costs.Find(x => x.item == cut);
            why = AIPlanShare.CraftDepositFirstText(cut, c.bag, c.owed);
            LastDepositWhyShape = AIPlanShare.CraftDepositFirstShape(cut);
            if (calls <= 0 && mark) AIShare.DepositFirst(cut, why);
            return calls;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("craft: deposit-first check failed (pressed as before)", e); why = LastDepositWhyShape = null; return sel.Calls; }
    }
    public static string Stale(World world, Entity player, AICandidate candidate) => Stale(world, player, candidate.craft);
    public static string Stale(World world, Entity player, AICraftSelection selected)
    {
        if (selected == null) return "요청 시점 제작 레시피 없음";
        if (!ReadRecipe(world, player, selected.Station, selected.Item, selected.ExpectedOutput, out var current, out string why)) return why;
        // 공용 검수 impl-2 B-2: right before the press as well — the pick's calls would now reach into another's share in the bag
        if (DepositFirstCalls(current, out string depFirst) < current.Calls && depFirst != null) return depFirst;
        string drawShort = ShareDrawShort(world, player, current);   // 공용생활 M4: right before the press as well (the shares may have moved since the pick)
        if (drawShort != null) return drawShort;
        if (current.RecipeIndex != selected.RecipeIndex || !SameRecipe(current.Recipe, selected.Recipe) || current.BaseOutput != selected.BaseOutput || current.CraftAmount != selected.CraftAmount || current.Costs.Count != selected.Costs.Count) return "선택 레시피의 출력/소비 조건이 바뀜";
        for (int i = 0; i < current.Costs.Count; i++) if (current.Costs[i] != selected.Costs[i]) return "제작 비용이 바뀜";
        foreach (var material in selected.Materials) if (!AIInventory.Read(world, player, material.Key, out var now) || !now.EqualsExact(material.Value)) return "선택 재료 슬롯의 물품/수량/상태가 바뀜";
        foreach (var material in selected.ChestMaterials) if (!AIInventory.Read(world, material.Key.chest, material.Key.slot, out var now) || !now.EqualsExact(material.Value)) return $"{AIStockScope.NearCraftLabel}의 재료 슬롯이 바뀜";
        return null;
    }
    public static FailureReasonFact? StaleFact(World world, Entity player, AICraftSelection selected)
    {
        if (selected == null) return FailureReasonFact.Fixed("요청 시점 제작 레시피 없음");
        AICraftSelection current; string why;
        try
        {
            if (!ReadRecipe(world, player, selected.Station, selected.Item, selected.ExpectedOutput, out current, out why, rethrow: true))
                return FailureReasonFact.Fixed(why, current?.ShortageShape ?? why);
        }
        catch (Exception e) { return FailureReasonFact.Fixed("레시피 규칙 미확인: " + e.Message, "레시피 규칙 미확인: " + e.GetType().Name); }
        if (DepositFirstCalls(current, out string depFirst) < current.Calls && depFirst != null) return FailureReasonFact.Fixed(depFirst, LastDepositWhyShape ?? depFirst);
        string drawShort = ShareDrawShort(world, player, current);
        if (drawShort != null) return FailureReasonFact.Fixed(drawShort, LastShareShortShape ?? drawShort);
        if (current.RecipeIndex != selected.RecipeIndex || !SameRecipe(current.Recipe, selected.Recipe) || current.BaseOutput != selected.BaseOutput || current.CraftAmount != selected.CraftAmount || current.Costs.Count != selected.Costs.Count) return FailureReasonFact.Fixed("선택 레시피의 출력/소비 조건이 바뀜");
        for (int i = 0; i < current.Costs.Count; i++) if (current.Costs[i] != selected.Costs[i]) return FailureReasonFact.Fixed("제작 비용이 바뀜");
        foreach (var material in selected.Materials) if (!AIInventory.Read(world, player, material.Key, out var now) || !now.EqualsExact(material.Value)) return FailureReasonFact.Fixed("선택 재료 슬롯의 물품/수량/상태가 바뀜");
        foreach (var material in selected.ChestMaterials) if (!AIInventory.Read(world, material.Key.chest, material.Key.slot, out var now) || !now.EqualsExact(material.Value)) return FailureReasonFact.Fixed($"{AIStockScope.NearCraftLabel}의 재료 슬롯이 바뀜");
        return null;
    }
    // Did the planned slots lose each cost? Each planned slot counts its own decrease (an increase there counts 0 and is
    // reported as hidden), so an inflow into an unplanned slot or chest never blocks the confirmation.
    public static bool ConsumedFromPlan(World world, Entity player, AICraftSelection selected, out bool hidden)
    {
        hidden = false; bool all = true;
        foreach (var cost in selected.Costs)
        {
            long seen = 0;
            foreach (var m in selected.Materials) if (m.Value.objectID == cost.id) seen += SlotDecrease(world, player, m.Key, m.Value, ref hidden);
            foreach (var m in selected.ChestMaterials) if (m.Value.objectID == cost.id) seen += SlotDecrease(world, m.Key.chest, m.Key.slot, m.Value, ref hidden);
            if (seen < cost.need) all = false;
        }
        return all;
    }
    private static int SlotDecrease(World world, Entity owner, int slot, ContainedObjectsBuffer before, ref bool hidden)
    {
        int was = AIInventory.Quantity(before), now = 0;
        if (world.EntityManager.Exists(owner) && AIInventory.Read(world, owner, slot, out var item) && item.objectID == before.objectID) now = AIInventory.Quantity(item);
        if (now >= was && was > 0) hidden = true;
        return math.max(0, was - now);
    }
    public static AISkill Make(AICandidate candidate)
    {
        var s = new CraftSkill(candidate.craft);
        if (!string.IsNullOrEmpty(candidate.key)) s.SetWorkKey(candidate.key, candidate.craft != null && !string.IsNullOrEmpty(candidate.craft.NormalizedKey) ? FailureWorkKeyFact.Named(candidate.key, candidate.craft.NormalizedKey) : FailureWorkKeyFact.Plain(candidate.key));
        return s;
    }
    public static int MainCount(World world, Entity player, ObjectID item)
    {
        long count = 0;
        for (int i = AIInventory.MainStart(world, player); i < AIInventory.MainEnd(world, player); i++) if (AIInventory.Read(world, player, i, out var value) && value.objectID == item && value.variation == 0) count += AIInventory.Quantity(value);
        return (int)Math.Min(int.MaxValue, count);
    }

    public class Station { public Entity entity; public ObjectID id; public float3 pos; public float dist; public List<ObjectID> recipes = new List<ObjectID>(); }

    // Crafting stations in view (entities with a recipe list), nearest first. The AI itself is included as "hand"
    // when the player entity has a recipe list.
    public static List<Station> StationsInView(World server, Entity player)
    {
        var res = new List<Station>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CanCraftObjectsBuffer>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (em.HasComponent<PlayerGhost>(e)) continue;
                if (IsCattleEntity(em, e)) continue;
                if (!IsBossStatueActivated(server, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var s = new Station { entity = e, id = em.GetComponentData<ObjectDataCD>(e).objectID, pos = p, dist = math.distance(me.xz, p.xz) };
                var b = em.GetBuffer<CanCraftObjectsBuffer>(e, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) s.recipes.Add(b[i].objectID);
                res.Add(s);
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    // Recipes the player can make without a station (the player entity's own recipe list), empty if none.
    public static List<ObjectID> HandRecipes(World server, Entity player)
    {
        var res = new List<ObjectID>();
        var em = server.EntityManager;
        if (!em.HasBuffer<CanCraftObjectsBuffer>(player)) return res;
        var b = em.GetBuffer<CanCraftObjectsBuffer>(player, true);
        for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) res.Add(b[i].objectID);
        return res;
    }

    // Appends the required crafting material ObjectIDs for an item directly into a set without allocating a list.
    public static void AddMaterialIds(ObjectID item, HashSet<ObjectID> into)
    {
        ObjectInfo info = PugDatabase.GetObjectInfo(item);
        if (info == null || info.requiredObjectsToCraft == null) return;
        foreach (var r in info.requiredObjectsToCraft) into.Add(r.objectID);
    }

    // Materials for one unit (ObjectInfo.requiredObjectsToCraft), and what is missing given the bag.
    public static List<(ObjectID id, int need, int have)> Materials(World server, Entity player, ObjectID item, int count)
        => Materials(server, player, item, count, null);
    // 모드성능2 R1 T1: inv — the bag counts read once by a caller that asks for many items in one go (the report's can_do, KnownItems);
    // null reads them here, as before
    public static List<(ObjectID id, int need, int have)> Materials(World server, Entity player, ObjectID item, int count, Dictionary<ObjectID, int> inv)
    {
        var res = new List<(ObjectID, int, int)>();
        ObjectInfo info = PugDatabase.GetObjectInfo(item);
        if (info == null || info.requiredObjectsToCraft == null) return res;
        if (inv == null) inv = AIBody.InventoryCounts(server, player);
        foreach (var r in info.requiredObjectsToCraft)
        {
            inv.TryGetValue(r.objectID, out int have);
            res.Add((r.objectID, (int)Math.Min(int.MaxValue, Math.Max(0L, (long)r.amount * count)), have));
        }
        return res;
    }

    public static string MaterialsText(List<(ObjectID id, int need, int have)> m)
    {
        var parts = new List<string>();
        foreach (var x in m) parts.Add($"{x.id} {x.have}/{x.need}");
        return parts.Count == 0 ? "재료 정보 없음" : string.Join(", ", parts);
    }

    public static bool HasMaterials(List<(ObjectID id, int need, int have)> m) => m.Count > 0 && m.TrueForAll(x => x.have >= x.need);

    // 사용자 플레이 3 B①·I: the real recipe of a craft step for one call, read where the step will be made — its where (a station
    // in view, or "hand"), or with no where the hand when it makes the item, else the nearest station in view that makes it
    // (CraftStepRecipe.At, as the brain's preparation reads it). The costs are kept when the materials are short (ReadRecipe
    // fills its result before the shortage and cursor checks; before this every short step read as an estimate). null: nothing
    // in view to read (the station is out of view, or none in view makes it) — the caller estimates (Materials). station: the
    // station read (Entity.Null for the hand).
    public static AICraftSelection StepRecipe(World server, Entity player, ObjectID item, string where, out Entity station)
    {
        station = Entity.Null;
        var view = StationsInView(server, player);
        var rows = view.ConvertAll(s => (StationId(s), s.recipes.Contains(item), Manual(server, s.entity), s.dist));
        string at = CraftStepRecipe.At(where, HandRecipes(server, player).Contains(item), rows);
        if (at == null) return null;
        if (at != CraftStepRecipe.Hand) { var s = view.Find(x => StationId(x) == at); if (s == null) return null; station = s.entity; }
        ReadRecipe(server, player, station, item, 1, out var sel, out _);
        return sel != null && sel.Costs.Count > 0 ? sel : null;
    }

    // 사용자 플레이 3 F (882.6 WaterCan): a recipe the executor cannot make at any station — ReadRecipe refuses it for the item
    // itself (CraftSupport.Why: any-material-with-tag recipes, no output rule — a stackable item only, 물뿌리개 제작 거절 2026-11-15 —,
    // no costs). null: makeable as far as the item goes.
    public static string ExecutorRefuses(World server, ObjectID item)
    {
        try
        {
            var em = server.EntityManager;
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (query.CalculateEntityCount() != 1) return null;
                var bank = query.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                ref var info = ref PugDatabase.GetEntityObjectInfo(item, bank);
                ref var costs = ref PugDatabase.GetRequiredObjectsToCraft(item, bank);
                return CraftSupport.Why(info.CraftingSettings.canOnlyUseAnyMaterialsWithTag != ObjectCategoryTag.None, info.isStackable, info.initialAmount, costs.Length);
            }
        }
        catch { return null; }
    }

    // The server's craft request singleton (an entity with a CraftBuffer).
    private static bool CraftBufferEntity(World server, out Entity e)
    {
        e = Entity.Null;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadWrite<CraftBuffer>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            e = q.GetSingletonEntity();
            return true;
        }
    }

    // Queues one craft action the way the server receives a client's: a real client sends UIInputActionDataRPC
    // {tick = server tick + 1, action = Craft, craftActionData = Create.Craft(...)} (SendClientInputSystem.cs:225,
    // InventoryHandler.cs:211-223) and the server's ReceiveUIInputActionsRPCSystem (:136-147) appends it to the
    // player's UIActionBuffer; TriggerUIActionsSystem (:199-222) then moves it into the CraftBuffer. The thin client
    // has no ghost entities to reference in an RPC, so the mod appends the same UIActionBuffer entry on the server.
    // Fallback (no UIActionBuffer): the CraftBuffer entry TriggerUIActionsSystem would add.
    public static bool QueueCraft(World server, Entity player, Entity station, ObjectID item, int amount, out string why)
    {
        why = "";
        if (station != Entity.Null && station != player && !IsBossStatueActivated(server, station))
        {
            why = "미활성화 보스 석상에서는 제작할 수 없음";
            return false;
        }
        var em = server.EntityManager;
        var data = Create.Craft(item, amount, 0, player, station);
        if (em.HasBuffer<UIActionBuffer>(player))
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var tick = FreeUIActionTick(em, player, q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick, out var buffer);
                    buffer.Add(new UIActionBuffer { tick = tick, actionData = new UIInputActionData { action = UIInputAction.Craft, craftActionData = data } });
                    why = "UIActionBuffer";
                    return true;
                }
            }
        }
        if (!CraftBufferEntity(server, out Entity cb)) { why = "서버 제작 요청 버퍼를 찾지 못함"; return false; }
        why = "CraftBuffer";
        var buf = em.GetBuffer<CraftBuffer>(cb);
        buf.Add(new CraftBuffer { playerEntity = player, craftActionData = data });
        return true;
    }

    // A client UI action (inventory change) queued like QueueCraft: a UIActionBuffer entry at the next free tick.
    public static bool QueueInventoryChange(World server, Entity player, InventoryChangeData change)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<UIActionBuffer>(player)) return false;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            var tick = FreeUIActionTick(em, player, q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick, out var buffer);
            buffer.Add(new UIActionBuffer { tick = tick, actionData = new UIInputActionData { action = UIInputAction.InventoryChange, inventoryChangeData = change } });
            return true;
        }
    }
    // The tick a new UI action is posted at, and the player's action buffer to add it to: the server's next tick, past the last
    // applied one, and not a tick a not yet applied entry of the buffer holds — the server applies one action per tick, so a second
    // entry at the same tick would never be applied. (UIActionBuffer can retain applied history: only a not yet applied entry
    // occupies its tick.)
    private static Unity.NetCode.NetworkTick FreeUIActionTick(EntityManager em, Entity player, Unity.NetCode.NetworkTick current, out DynamicBuffer<UIActionBuffer> buffer)
    {
        var tick = current; tick.Add(1u);
        var last = em.HasComponent<UIActionsCD>(player) ? em.GetComponentData<UIActionsCD>(player).lastActionTick : Unity.NetCode.NetworkTick.Invalid;
        if (last.IsValid && !tick.IsNewerThan(last)) { tick = last; tick.Add(1u); }
        buffer = em.GetBuffer<UIActionBuffer>(player);
        for (bool collision = true; collision;)
        {
            collision = false;
            for (int i = 0; i < buffer.Length; i++)
            {
                var existing = buffer[i].tick;
                if (existing.IsValid && (!last.IsValid || existing.IsNewerThan(last)) && existing == tick)
                { tick.Add(1u); collision = true; break; }
            }
        }
        return tick;
    }

    // Maintenance requires observable UI posting/consumption evidence. No CraftBuffer fallback is used here.
    public static bool QueueCraftAction(World server, Entity player, CraftActionData action, out Unity.NetCode.NetworkTick postedTick, out string why)
    {
        return QueueObservedUIAction(server, player, new UIInputActionData { action = UIInputAction.Craft, craftActionData = action }, out postedTick, out why);
    }

    public static bool QueueInventoryChange(World server, Entity player, InventoryChangeData change, out Unity.NetCode.NetworkTick postedTick, out string why)
    {
        return QueueObservedUIAction(server, player, new UIInputActionData { action = UIInputAction.InventoryChange, inventoryChangeData = change }, out postedTick, out why);
    }

    internal static bool QueueTeleportAction(World server, Entity player, float3 destination, out Unity.NetCode.NetworkTick postedTick, out string why)
        => QueueObservedUIAction(server, player, new UIInputActionData { action = UIInputAction.Teleport, position = destination.xz }, out postedTick, out why);

    private static bool QueueObservedUIAction(World server, Entity player, UIInputActionData action, out Unity.NetCode.NetworkTick postedTick, out string why)
    {
        postedTick = Unity.NetCode.NetworkTick.Invalid;
        why = "정상 UI 요청의 게시/처리 tick 조건 미확인";
        if (server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        em.CompleteAllTrackedJobs();
        if (!em.Exists(player) || !em.HasBuffer<UIActionBuffer>(player) || !em.HasComponent<UIActionsCD>(player)) return false;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
        {
            if (query.CalculateEntityCount() != 1) return false;
            var current = query.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
            if (!current.IsValid) return false;
            var tick = FreeUIActionTick(em, player, current, out var buffer);
            buffer.Add(new UIActionBuffer { tick = tick, actionData = action });
            postedTick = tick; why = "UIActionBuffer: 정상 요청 게시, 실제 처리 확인 대기"; return true;
        }
    }

    // True once the server has processed postedTick through TriggerUIActionsSystem and InventoryUpdateSystem.
    public static bool UIActionSettled(World server, Entity player, Unity.NetCode.NetworkTick postedTick)
    {
        if (!postedTick.IsValid || server == null || !server.IsCreated) return true;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<UIActionsCD>(player)) return true;
        em.CompleteDependencyBeforeRO<UIActionsCD>();
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
        {
            if (query.CalculateEntityCount() != 1) return true;
            var current = query.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
            var applied = em.GetComponentData<UIActionsCD>(player).lastActionTick;
            return current.IsValid && current.IsNewerThan(postedTick) && applied.IsValid && !postedTick.IsNewerThan(applied);
        }
    }

    // The crafting output slot of the player's inventory is the "item held on the cursor": a hand or station craft
    // puts the made item there (InventoryUtility.Craft :1715-1760 writes craftingCD.outputSlotIndex), and while
    // something is there the equipment cannot be used (EquipmentUpdateSystem.Execute: hasItemInMouse) and a different
    // item cannot be crafted (CanCraft :1645-1650). A player puts it into the bag; the AI does the same with the
    // client's MoveOrDropItem inventory change. Returns the item that was there (None if empty).
    public static ObjectID CursorItem(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasComponent<CraftingCD>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return ObjectID.None;
        int outIdx = em.GetComponentData<CraftingCD>(player).outputSlotIndex;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        return outIdx < 0 || outIdx >= buf.Length ? ObjectID.None : buf[outIdx].objectID;
    }

    public static ObjectID StowCursorItem(World server, Entity player, out int amount)
    {
        amount = 0;
        var em = server.EntityManager;
        if (!em.HasComponent<CraftingCD>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return ObjectID.None;
        int outIdx = em.GetComponentData<CraftingCD>(player).outputSlotIndex;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (outIdx < 0 || outIdx >= buf.Length || buf[outIdx].objectID == ObjectID.None) return ObjectID.None;
        var id = buf[outIdx].objectID; amount = buf[outIdx].amount;
        float3 pos = em.GetComponentData<LocalTransform>(player).Position;
        // S1/S2 (2026-11-10 가방상자-결함수정): the destination range ends at the open main size (MainEnd), as the game UI's
        // own bag, not at the cursor slot index (50 = maxSize, which also covers bag slots not opened yet)
        if (!QueueInventoryChange(server, player, Create.MoveOrDropItem(player, outIdx, player, 0, AIInventory.MainEnd(server, player), pos))) return ObjectID.None;
        return id;
    }

    // Recipe list of a station kind from its prefab (the same list the station's crafting UI shows); cached.
    private static readonly Dictionary<ObjectID, List<ObjectID>> _prefabRecipes = new Dictionary<ObjectID, List<ObjectID>>();
    public static List<ObjectID> PrefabRecipes(World server, ObjectID station)
    {
        if (_prefabRecipes.TryGetValue(station, out var l)) return l;
        l = new List<ObjectID>();
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(station, bank, 0);
                if (prefab != Entity.Null && em.HasBuffer<CanCraftObjectsBuffer>(prefab))
                {
                    var b = em.GetBuffer<CanCraftObjectsBuffer>(prefab, true);
                    for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) l.Add(b[i].objectID);
                }
            }
        }
        catch { }
        _prefabRecipes[station] = l;
        return l;
    }

    // Reads one-call material costs (and bag counts) for a remembered station, preferring exact prefab button costs when stationId is known.
    private static List<(ObjectID id, int need, int have)> RememberedUnitMaterials(World world, Entity player, ObjectID item, int2 stationTile, ObjectID stationId)
    {
        if (stationId != ObjectID.None)
        {
            var costCtx = CaptureButtonCostContext(world, player);
            if (TryPrefabUnitButtonCosts(world, player, stationId, stationTile, item, in costCtx, out _, out var unitCosts))
            {
                var inv = AIBody.InventoryCounts(world, player);
                return unitCosts.ConvertAll(x => (x.id, x.need, inv.TryGetValue(x.id, out int h) ? h : 0));
            }
        }
        return Materials(world, player, item, 1);
    }

    // Checks whether crafting item at a remembered station tile is confirmed material-short (no unseen chest within 10 tiles).
    internal static bool IsMaterialShortAt(World world, Entity player, ObjectID item, int2 stationTile, string whereLabel, ObjectID stationId = ObjectID.None)
    {
        var m = RememberedUnitMaterials(world, player, item, stationTile, stationId);
        if (m.Count == 0) return false;
        var near = AIChestStock.Near(stationTile, whereLabel ?? "", AIStockScope.NearKind.Craft);
        if (near != null && near.Unseen.Count > 0) return false;
        var counted = new List<(string item, int need, int bag, int chests)>(m.Count);
        foreach (var x in m)
        {
            int chest = near != null ? near.Count(x.id.ToString()) : 0;
            if (AIStockJudge.Short(x.need, x.have, chest)) return true;
            counted.Add((x.id.ToString(), x.need, x.have, chest));
        }
        return ShareDrawShortAt(stationTile, counted) != null;
    }

    // Out-of-view known stations: personal memory (excluding base-gone) plus base-synced board stations, nearest first.
    internal static List<AIMemory.Station> KnownMemoryAndBaseStations(float3 pos)
    {
        var list = new List<AIMemory.Station>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in AIMemory.RememberedStations(pos))
        {
            string key = AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y);
            if (AIShare.IsBaseGone(key, s.seenUnix)) continue;
            if (seen.Add(key)) list.Add(s);
        }
        foreach (var b in AIShare.BaseBoardStations(s => !s.Pot))
        {
            if (!seen.Add(b.Key)) continue;
            if (!Enum.TryParse(b.Kind, out ObjectID id) || id == ObjectID.None) continue;
            list.Add(new AIMemory.Station { id = id, tile = new int2(b.X, b.Y), seenUnix = b.SeenMs / 1000 });
        }
        list.Sort((a, b) =>
        {
            int dc = math.distancesq(pos.xz, (float2)a.tile).CompareTo(math.distancesq(pos.xz, (float2)b.tile));
            if (dc != 0) return dc;
            int xc = a.tile.x.CompareTo(b.tile.x);
            return xc != 0 ? xc : a.tile.y.CompareTo(b.tile.y);
        });
        return list;
    }

    // All remembered or base-synced manual stations capable of crafting item, nearest first, without recording side-effect failure reasons.
    internal static List<AIMemory.Station> RememberedStationsFor(World server, Entity player, ObjectID item, string kindFilter = null)
    {
        var list = new List<AIMemory.Station>();
        foreach (var s in KnownMemoryAndBaseStations(AIBody.Pos(server, player)))
        {
            if (!string.IsNullOrEmpty(kindFilter) && !string.Equals(s.id.ToString(), kindFilter, StringComparison.Ordinal)) continue;
            if (!PrefabRecipes(server, s.id).Contains(item)) continue;
            if (!PrefabManual(server, s.id)) continue;
            list.Add(s);
        }
        return list;
    }

    private static bool CanActAtVisibleStation(World world, Entity player, Entity stationEntity, ObjectID item, int requested)
    {
        if (!ReadRecipe(world, player, stationEntity, item, requested, out var recipe, out _)) return false;
        int calls = DepositFirstCalls(recipe, out string depFirst, mark: false);
        if (calls <= 0 && depFirst != null) return false;
        if (calls < recipe.Calls && !ReadRecipe(world, player, stationEntity, item, calls * recipe.BaseOutput, out recipe, out _)) return false;
        return ShareDrawShort(world, player, recipe) == null;
    }

    // Stand tiles around a visible station that AIWalkStep can directly arrive at (not object-blocked, within walk tolerance, and no blocked orthogonal pair for diagonal corners).
    internal static List<int2> DirectWalkStandsFor(World world, Entity player, ObjectID stationId, int2 tile, float reach)
    {
        var raw = StandTilesFor(world, player, new AIMemory.Station { id = stationId, tile = tile });
        if (raw.Count == 0) return raw;
        var tr = new AITileReader(world);
        HashSet<int2> objBlocked;
        try { objBlocked = AIObjects.BlockedInView(world, player, out _); } catch { objBlocked = null; }
        float tol = reach - 0.4f;
        var res = new List<int2>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            int2 st = raw[i];
            if (math.distance((float2)st, (float2)tile) > tol) continue;
            if (objBlocked != null && objBlocked.Contains(st)) continue;
            if (st.x != tile.x && st.y != tile.y)
            {
                var a = new int2(st.x, tile.y);
                var b = new int2(tile.x, st.y);
                if (!tr.Walkable(a) || !tr.Walkable(b) || (objBlocked != null && (objBlocked.Contains(a) || objBlocked.Contains(b))))
                    continue;
            }
            res.Add(st);
        }
        return res;
    }

    // Returns true when an in-view station is within StationRange or reachable by a usable direct walk-only route.
    internal static bool CanReachVisibleStationWalkOnly(World world, Entity player, ObjectID stationId, int2 tile)
    {
        float dist = math.distance(AIBody.Pos(world, player).xz, (float2)tile);
        if (dist <= StationRange) return true;
        var stands = DirectWalkStandsFor(world, player, stationId, tile, StationRange);
        return stands.Count > 0 && AIBrain.CanUseApproachPlan(AIApproach.FirstCached(world, player, stands, out _, out _, walkOnly: true));
    }

    // Plans a non-walkOnly approach route to a station: tries StandTilesFor first and falls back to RootStandTilesFor only on failure.
    internal static bool TryApproachPlan(World server, Entity player, AIMemory.Station s, out int2 stand, out int steps,
        out string rejectWhy, Action<(float Dist, float Seconds)> routeCost = null)
    {
        var plan = AIApproach.FirstCached(server, player, StandTilesFor(server, player, s), out stand, out string why);
        if (AIBrain.CanUseApproachPlan(plan))
        {
            routeCost?.Invoke(AIWarpRuntime.EstimateDirect(server, player, s.tile, plan));
            steps = plan.path.Count;
            rejectWhy = "";
            return true;
        }
        var roots = RootStandTilesFor(server, player, s);
        if (roots.Count > 0)
        {
            var rootPlan = AIApproach.FirstCached(server, player, roots, out int2 rootStand, out _);
            if (AIBrain.CanUseApproachPlan(rootPlan))
            {
                stand = rootStand;
                routeCost?.Invoke(AIWarpRuntime.EstimateDirect(server, player, s.tile, rootPlan));
                steps = rootPlan.path.Count;
                rejectWhy = "";
                return true;
            }
        }
        steps = -1;
        rejectWhy = AIBrain.ApproachRouteRejectWhy(plan, why);
        return false;
    }

    // Read-only craft approach probe sharing recipe, manual-station, and 10-tile stock checks with candidate generation.
    internal static DestApproachProbe EvaluateCraftApproach(World world, Entity player, AIObservation observation, AIGoal g, string stickyTargetKey, bool hasPlanWait,
        Func<string, bool> isExhausted, Func<ObjectID, bool> hasTeamStationAlt, Func<ObjectID, bool> hasBagPlaceSpot)
    {
        var p = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Craft || g.item == ObjectID.None) return p;
        var sel = AILife.ForGoal(g);
        if (sel == null || AILife.RequestSatisfied(sel)) return p;
        int requested = sel.RequestedCount > 0 ? sel.RequestedCount : 1;
        if (g.count > 0)
        {
            AIGoals.StepProgress(world, player, out var gcHave, out long gcGot, out _, out _);
            int rem = AIGoalCount.NeedToAdd(g.countIs, g.count, gcHave?.Total ?? 0, gcGot);
            if (rem <= 0) return p;
            requested = math.min(requested, rem);
        }
        string where = AILifeGoalForm.Text(g.where) ?? "";
        if (where == "hand") return p;
        bool directNamed = where != "" && where.Contains("@");
        var obs = observation ?? AIObservation.Take(world, player, false);
        var hand = HandRecipes(world, player);
        if (!directNamed && where == "" && hand.Contains(g.item)) return p;

        Action<(float Dist, float Seconds)> saveFirstRoute = null;
        saveFirstRoute = direct =>
        {
            saveFirstRoute = null;
            p.WarpDirect = direct;
        };
        var inView = StationsInView(world, player);
        if (directNamed)
        {
            var seen = inView.Find(s => StationId(s) == where);
            if (seen != null)
            {
                if (!Manual(world, seen.entity) || !seen.recipes.Contains(g.item)) return p;
                if (!CanActAtVisibleStation(world, player, seen.entity, g.item, requested)) return p;
                var tile = AIBody.TileOf(seen.pos);
                bool canAct = CanReachVisibleStationWalkOnly(world, player, seen.id, tile);
                int steps = 0; string routeWhy = "";
                bool usable = canAct || TryApproachPlan(world, player, new AIMemory.Station { id = seen.id, tile = tile }, out _, out steps, out routeWhy, saveFirstRoute);
                p.Eligible = true;
                p.DirectNamed = true;
                p.HasAlternative = false;
                p.CanActNow = canAct;
                p.RouteSteps = canAct ? 0 : usable ? steps : -1;
                p.X = tile.x;
                p.Y = tile.y;
                p.Prefix = "제작대 접근";
                p.TargetLabel = $"제작대 {seen.id} ({tile.x},{tile.y})";
                p.TargetKey = where;
                p.StationId = seen.id.ToString();
                p.RouteWhy = usable ? "" : routeWhy;
                return p;
            }
            AIMemory.Station? memFound = null;
            foreach (var mem in KnownMemoryAndBaseStations(obs.pos))
            {
                string mid = AIPlaces.ObjectId("station", mem.id.ToString(), mem.tile.x, mem.tile.y);
                if (mid == where) { memFound = mem; break; }
            }
            if (!memFound.HasValue) return p;
            var target = memFound.Value;
            if (!PrefabRecipes(world, target.id).Contains(g.item) || !PrefabManual(world, target.id)) return p;
            if (IsMaterialShortAt(world, player, g.item, target.tile, where, target.id)) return p;
            bool memUsable = TryApproachPlan(world, player, target, out _, out int memSteps, out string memRouteWhy, saveFirstRoute);
            p.Eligible = true;
            p.DirectNamed = true;
            p.HasAlternative = false;
            p.CanActNow = false;
            p.RouteSteps = memUsable ? memSteps : -1;
            p.X = target.tile.x;
            p.Y = target.tile.y;
            p.Prefix = "제작대 접근";
            p.TargetLabel = $"제작대 {target.id} ({target.tile.x},{target.tile.y})";
            p.TargetKey = where;
            p.StationId = target.id.ToString();
            p.RouteWhy = memUsable ? "" : memRouteWhy;
            return p;
        }

        if (where != "") return p;

        bool canActNow = false;
        bool hasAlt = hasPlanWait;
        AIMemory.Station? stickyNoRoute = null; string stickyKey = ""; string stickyWhy = "";
        AIMemory.Station? firstNoRoute = null; string firstKey = ""; string firstWhy = "";
        AIMemory.Station? firstRoutable = null; string firstRoutableKey = ""; int firstRoutableSteps = -1;
        var seenChecked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in inView)
        {
            if (!Manual(world, s.entity) || !s.recipes.Contains(g.item)) continue;
            if (!CanActAtVisibleStation(world, player, s.entity, g.item, requested)) continue;
            var tile = AIBody.TileOf(s.pos);
            string sid = StationId(s);
            seenChecked.Add(sid);
            if (CanReachVisibleStationWalkOnly(world, player, s.id, tile)) { canActNow = true; hasAlt = true; break; }
            var smem = new AIMemory.Station { id = s.id, tile = tile };
            if (TryApproachPlan(world, player, smem, out _, out int visSteps, out string rejectWhy, saveFirstRoute))
            {
                hasAlt = true;
                if (!firstRoutable.HasValue) { firstRoutable = smem; firstRoutableKey = sid; firstRoutableSteps = visSteps; }
                continue;
            }
            if (isExhausted != null && isExhausted(sid)) continue;
            if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, sid, StringComparison.Ordinal))
            {
                stickyNoRoute = smem; stickyKey = sid; stickyWhy = rejectWhy;
            }
            if (!firstNoRoute.HasValue)
            {
                firstNoRoute = smem; firstKey = sid; firstWhy = rejectWhy;
            }
        }

        var remStations = RememberedStationsFor(world, player, g.item);
        var stationKinds = new HashSet<ObjectID>();
        foreach (var mem in remStations)
        {
            stationKinds.Add(mem.id);
            string mid = AIPlaces.ObjectId("station", mem.id.ToString(), mem.tile.x, mem.tile.y);
            if (seenChecked.Contains(mid)) continue;
            if (IsMaterialShortAt(world, player, g.item, mem.tile, mid, mem.id)) continue;
            if (TryApproachPlan(world, player, mem, out _, out int remSteps, out string rejectWhy, saveFirstRoute))
            {
                hasAlt = true;
                if (!firstRoutable.HasValue) { firstRoutable = mem; firstRoutableKey = mid; firstRoutableSteps = remSteps; }
                continue;
            }
            if (isExhausted != null && isExhausted(mid)) continue;
            if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, mid, StringComparison.Ordinal))
            {
                stickyNoRoute = mem; stickyKey = mid; stickyWhy = rejectWhy;
            }
            if (!firstNoRoute.HasValue)
            {
                firstNoRoute = mem; firstKey = mid; firstWhy = rejectWhy;
            }
        }

        if (!hasAlt && where == "")
        {
            var inv = AIBody.InventoryCounts(world, player);
            foreach (var kv in inv)
                if (kv.Value > 0 && PrefabManual(world, kv.Key) && PrefabRecipes(world, kv.Key).Contains(g.item))
                    stationKinds.Add(kv.Key);
            foreach (var sk in stationKinds)
            {
                if (hasTeamStationAlt != null && hasTeamStationAlt(sk)) { hasAlt = true; break; }
                if (inv.TryGetValue(sk, out int haveSk) && haveSk > 0 && hasBagPlaceSpot != null && hasBagPlaceSpot(sk))
                {
                    hasAlt = true;
                    break;
                }
            }
        }

        AIMemory.Station? chosen = stickyNoRoute ?? firstNoRoute ?? firstRoutable;
        if (!chosen.HasValue)
        {
            if (canActNow)
            {
                p.Eligible = true;
                p.DirectNamed = false;
                p.HasAlternative = true;
                p.CanActNow = true;
                p.RouteSteps = 0;
                p.Prefix = "제작대 접근";
            }
            return p;
        }
        var ch = chosen.Value;
        bool useSticky = stickyNoRoute.HasValue;
        bool useFirstNoRoute = !useSticky && firstNoRoute.HasValue;
        p.Eligible = true;
        p.DirectNamed = false;
        p.HasAlternative = hasAlt;
        p.CanActNow = canActNow;
        p.RouteSteps = useSticky || useFirstNoRoute ? -1 : firstRoutableSteps;
        if (p.RouteSteps < 0) p.WarpDirect = default;
        p.X = ch.tile.x;
        p.Y = ch.tile.y;
        p.Prefix = "제작대 접근";
        p.TargetLabel = $"제작대 {ch.id} ({ch.tile.x},{ch.tile.y})";
        p.TargetKey = useSticky ? stickyKey : useFirstNoRoute ? firstKey : firstRoutableKey;
        p.StationId = ch.id.ToString();
        p.RouteWhy = useSticky ? stickyWhy : useFirstNoRoute ? firstWhy : "";
        return p;
    }

    // A remembered station (seen or placed by the AI, now out of view) that makes the item, nearest first.
    public static AIMemory.Station? RememberedStationFor(World server, Entity player, ObjectID item, bool recordWhy = true)
    {
        foreach (var s in KnownMemoryAndBaseStations(AIBody.Pos(server, player)))
        {
            if (!PrefabRecipes(server, s.id).Contains(item)) continue;
            if (!IsBossStatueKindActivated(server, s.id, s.tile)) continue;
            if (!PrefabManualKind(server, s.id)) { if (recordWhy) NoExact(item.ToString(), AIPlaces.ObjectId("station", s.id.ToString(), s.tile.x, s.tile.y), "기억한 자동 가공 시설은 제작처로 세지 않음(smelt put·take로)"); continue; }
            return s;
        }
        return null;
    }

    // Tiles next to a station's footprint (from the game data's prefab size, as AIObjects) that are walkable and known
    // (seen now or before), nearest to the AI first: where to stand to use a remembered station.
    public static List<int2> StandTilesFor(World server, Entity player, AIMemory.Station s) => RingTiles(server, player, s, false);
    // 가방상자 실기4 결함 6 (3c: chest (-47,13), all eight tiles round it walls — no stand, so no way and no errand ever): the
    // known wall tiles next to the footprint, the footprint's sides before its corners, nearest to the AI first. A walk whose
    // target is such a wall digs to it and through it (TunnelSkill, target wall); for a chest closed in by walls only.
    public static List<int2> WallTilesFor(World server, Entity player, AIMemory.Station s) => RingTiles(server, player, s, true);

    // Visible, non-protected, non-crop big-root tiles adjacent to a station footprint, ordered sides before corners and nearest first.
    public static List<int2> RootStandTilesFor(World server, Entity player, AIMemory.Station s)
    {
        var res = new List<int2>();
        ObjectInfo info = PugDatabase.GetObjectInfo(s.id);
        int2 size = info != null ? new int2(math.max(1, info.prefabTileSize.x), math.max(1, info.prefabTileSize.y)) : new int2(1, 1);
        int2 corner = info != null ? new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y) : int2.zero;
        int2 b = s.tile + corner;
        if (info != null && info.centerIsAtEntityPosition) b = s.tile - size / 2;
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        Dictionary<int2, AIFarm.Crop> crops = null;
        for (int x = b.x - 1; x <= b.x + size.x; x++)
            for (int y = b.y - 1; y <= b.y + size.y; y++)
            {
                bool inside = x >= b.x && x < b.x + size.x && y >= b.y && y < b.y + size.y;
                if (inside) continue;
                var t = new int2(x, y);
                if (!AIVision.CanSee(me, t) || !RootSkill.IsRoot(tr, t) || tr.HasWall(t, out _, out _, out _) || AIEdge.IsProtectedRoot(t)) continue;
                if (crops == null) crops = AIFarm.CropsInView(server, me);
                if (crops.ContainsKey(t)) continue;
                res.Add(t);
            }
        bool Corner(int2 t) => (t.x < b.x || t.x >= b.x + size.x) && (t.y < b.y || t.y >= b.y + size.y);
        res.Sort((p, q) => Corner(p) != Corner(q) ? Corner(p).CompareTo(Corner(q)) : math.distance(me.xz, (float2)p).CompareTo(math.distance(me.xz, (float2)q)));
        return res;
    }
    private static List<int2> RingTiles(World server, Entity player, AIMemory.Station s, bool walls)
    {
        var res = new List<int2>();
        ObjectInfo info = PugDatabase.GetObjectInfo(s.id);
        int2 size = info != null ? new int2(math.max(1, info.prefabTileSize.x), math.max(1, info.prefabTileSize.y)) : new int2(1, 1);
        int2 corner = info != null ? new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y) : int2.zero;
        int2 b = s.tile + corner;
        if (info != null && info.centerIsAtEntityPosition) b = s.tile - size / 2;
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        HashSet<int2> blocked = null;
        if (!walls) { try { blocked = AIObjects.BlockedInView(server, player, out _); } catch (Exception e) { AIPlayerSpikeMod.LogError("craft: the blocked tiles could not be read; the stands round the box are not put in order by them", e); } }
        for (int x = b.x - 1; x <= b.x + size.x; x++)
            for (int y = b.y - 1; y <= b.y + size.y; y++)
            {
                var t = new int2(x, y);
                bool inside = x >= b.x && x < b.x + size.x && y >= b.y && y < b.y + size.y;
                if (inside) continue;
                if (!(AIVision.CanSee(me, t) || AITravel.Known(t)) || !(walls ? tr.HasWall(t, out _, out _, out _) : tr.Walkable(t))) continue;
                res.Add(t);
            }
        bool Corner(int2 t) => (t.x < b.x || t.x >= b.x + size.x) && (t.y < b.y || t.y >= b.y + size.y);
        bool ObjBlocked(int2 t) => blocked != null && AIVision.CanSee(me, t) && blocked.Contains(t) && !AIEdge.PassDoorTile(t);
        res.Sort((p, q) =>
        {
            if (walls)
            {
                bool cp = Corner(p), cq = Corner(q);
                if (cp != cq) return cp.CompareTo(cq);
            }
            else
            {
                bool bp = ObjBlocked(p), bq = ObjBlocked(q);
                if (bp != bq) return bp.CompareTo(bq);
            }
            return math.distance(me.xz, (float2)p).CompareTo(math.distance(me.xz, (float2)q));
        });
        return res;
    }

    // A recipe this character knows (AICraftChain: the hand, or a button station kind it has seen — in view, remembered, on the base
    // board or in the bag). where: the place to make it now (AICraftChain.Craftable), else its maker kind with no known place.
    // input: the facts gathered once by a caller that asks for many items (ChainInputFor); null gathers them here.
    public static bool KnownRecipe(World server, Entity player, ObjectID item, out string where, bool recordWhy = true, ChainInput input = null)
    {
        if (input == null) input = ChainInputFor(server, player);
        if (!input.Open.Contains(item.ToString())) { where = ""; return false; }
        RememberedStationFor(server, player, item, recordWhy);
        where = AICraftChain.Craftable(input).TryGetValue(item.ToString(), out var at) ? AICraftChain.PlaceText(at) : $"{AICraftChain.MakerOf(input, item.ToString())}(놓인 곳 모름)";
        return true;
    }

    // The facts AICraftChain reads, gathered once: the hand recipes; the button station kinds whose recipes are open
    // (AIKnowledge.OpenStationKinds) with their prefab recipes; each kind's best place — the nearest in view (0), the nearest
    // remembered or on the base board (1), the bag (2); one unit's materials with the bag's count.
    internal static ChainInput ChainInputFor(World server, Entity player, AIObservation withTiles = null, Dictionary<ObjectID, int> inv = null)
    {
        if (inv == null) inv = AIBody.InventoryCounts(server, player);
        var c = new ChainInput();
        foreach (var h in HandRecipes(server, player)) { c.Hand.Add(h.ToString()); c.Open.Add(h.ToString()); }
        foreach (var k in AIKnowledge.OpenStationKinds(server, player, withTiles, inv))
        {
            if (!PrefabManual(server, k)) continue;
            var recipes = new List<string>();
            foreach (var r in PrefabRecipes(server, k)) { recipes.Add(r.ToString()); c.Open.Add(r.ToString()); }
            c.StationRecipes[k.ToString()] = recipes;
        }
        void Put(ObjectID kind, int rank, string words, int inBag)
        {
            string key = kind.ToString();
            if (!c.Places.TryGetValue(key, out var p) || rank < p.Rank) c.Places[key] = (rank, words, inBag);
        }
        foreach (var s in StationsInView(server, player))
        {
            if (!Manual(server, s.entity)) continue;
            var t = AIBody.TileOf(s.pos);
            Put(s.id, 0, $"{AIPlaces.ObjectId("station", s.id.ToString(), t.x, t.y)}, 화면 안", 0);
        }
        foreach (var m in KnownMemoryAndBaseStations(AIBody.Pos(server, player)))
            if (PrefabManual(server, m.id)) Put(m.id, 1, $"{AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y)}, 기억·화면 밖", 0);
        foreach (var kv in inv)
            if (kv.Value > 0 && PrefabManual(server, kv.Key)) { Put(kv.Key, 2, $"가방에 {kv.Value}개 — 놓아야 씀", kv.Value); c.Bag.Add(kv.Key.ToString()); }
        c.Mats = id => Enum.TryParse(id, out ObjectID oid)
            ? Materials(server, player, oid, 1, inv).ConvertAll(m => (m.id.ToString(), m.need, m.have))
            : new List<(string Item, int Need, int Have)>();
        return c;
    }

    // The station in the bag that makes item; None if none.
    internal static ObjectID BagStationFor(World server, Entity player, ObjectID item, ChainInput input = null)
    {
        string s = AICraftChain.BagStation(input ?? ChainInputFor(server, player), item.ToString());
        return s != null && Enum.TryParse(s, out ObjectID id) ? id : ObjectID.None;
    }

    // A station that makes item is in the bag (also when the same kind is in view or remembered).
    internal static bool HasBagStation(World server, Entity player, ObjectID item, ChainInput input = null)
        => AICraftChain.BagHas(input ?? ChainInputFor(server, player), item.ToString());

    // The chain of stations to item with each link's materials (AICraftChain.Find · Words).
    public static string ChainFact(World server, Entity player, ObjectID item, ChainInput input = null)
    {
        try
        {
            var c = input ?? ChainInputFor(server, player);
            var links = AICraftChain.Find(c, item.ToString(), out bool unknown, out string stuck, out bool stuckLoop);
            return AICraftChain.Words(item.ToString(), links, unknown, stuck, stuckLoop);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("craft: chain fact failed", e); }
        return AICraftChain.UnknownWords(item.ToString());
    }

    // A craft step's refusal at its start: not a known recipe, or no place to make it now (with the chain); null when it can start.
    public static string CraftWayRefusal(World server, Entity player, ObjectID item)
    {
        var c = ChainInputFor(server, player);
        if (!c.Open.Contains(item.ToString())) return AICraftChain.UnknownWords(item.ToString());
        if (!AICraftChain.HasPlace(c, item.ToString())) return ChainFact(server, player, item, c);
        return null;
    }

    // Moves an item from the bag into the hotbar (an empty hotbar slot, else a broken same-ID slot when fromSlot is given,
    // else the last one holding neither pick nor weapon). When fromSlot >= 0, uses that exact slot without picking another slot of the same ID.
    public static int HotbarSlotFor(World server, Entity player, ObjectID item, out string swap, int fromSlot = -1)
    {
        swap = "";
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int bag = -1;
        if (fromSlot >= 0)
        {
            if (fromSlot >= buf.Length || buf[fromSlot].objectID != item) return -1;
            if (fromSlot < 10) return fromSlot;
            bag = fromSlot;
        }
        else
        {
            for (int i = 0; i < 10 && i < buf.Length; i++) if (buf[i].objectID == item) return i;
            for (int i = 10; i < buf.Length; i++) if (buf[i].objectID == item && AIInventory.Can(server, player, i, SlotAct.Whole)) { bag = i; break; }
            if (bag < 0) return -1;
        }
        int hot = AIHotbarPinGame.WorkSlot(server, player, buf, fromSlot);
        if (hot < 0 && AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, bag, -1, -1,
            AIInventory.HeldSlot(server, player), true, "craft-hotbar", out int borrowed))
        {
            swap = $"borrowed hotbar slot {borrowed} for bag slot {bag}";
            return borrowed;
        }
        if (hot < 0) return -1;
        var a = buf[hot]; var b = buf[bag];
        AIQuickStack.SwapSlots(em, player, buf, hot, bag);
        AIMaintenance.NoteSwap(hot, a, bag, b);
        swap = $"swapped {b.objectID} from bag slot {bag} into hotbar slot {hot}";
        return hot;
    }

    // TEST ONLY diagnosis: stations in view, hand recipes, a few recipes.
    public static void Diagnose(World server, Entity player)
    {
        var st = StationsInView(server, player);
        var parts = new List<string>();
        foreach (var s in st) parts.Add($"{s.id} ({s.pos.x:F0},{s.pos.z:F0}) d={s.dist:F1} recipes={s.recipes.Count}[{string.Join(",", s.recipes.GetRange(0, Math.Min(12, s.recipes.Count)))}]");
        var hand = HandRecipes(server, player);
        var rec = new List<string>();
        foreach (var id in new[] { ObjectID.WoodenWorkBench, ObjectID.WoodSword, ObjectID.WoodMiningPick, ObjectID.CopperMiningPick, ObjectID.CopperBar, ObjectID.Furnace, ObjectID.Torch, ObjectID.CopperSword })
            rec.Add($"{id}=[{MaterialsText(Materials(server, player, id, 1))}]");
        AIPlayerSpikeMod.Log($"TEST-ONLY craft: stations in view {st.Count}: {string.Join(" | ", parts)}; hand recipes {hand.Count}: [{string.Join(",", hand)}]; recipes: {string.Join("; ", rec)}");
        try
        {
            var em1 = server.EntityManager;
            using (var q = em1.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                foreach (var sid in new[] { ObjectID.WoodenWorkBench, ObjectID.Furnace })
                {
                    Entity prefab = PugDatabase.GetPrimaryPrefabEntity(sid, bank, 0);
                    var l = new List<string>();
                    if (prefab != Entity.Null && em1.HasBuffer<CanCraftObjectsBuffer>(prefab))
                    {
                        var b = em1.GetBuffer<CanCraftObjectsBuffer>(prefab, true);
                        for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) l.Add($"{b[i].objectID}[{MaterialsText(Materials(server, player, b[i].objectID, 1))}]");
                    }
                    AIPlayerSpikeMod.Log($"TEST-ONLY craft: {sid} prefab recipes {l.Count}: {string.Join("; ", l)}");
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.Log("TEST-ONLY craft: prefab recipes failed " + e.Message); }
        // destructible objects in view (what could give wood etc.)
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        var objs = new Dictionary<ObjectID, (int n, float d)>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<PickUpItemCD>(e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var id = em.GetComponentData<ObjectDataCD>(e).objectID;
                objs.TryGetValue(id, out var v);
                objs[id] = (v.n + 1, v.n == 0 ? math.distance(me.xz, p.xz) : math.min(v.d, math.distance(me.xz, p.xz)));
            }
        }
        var ol = new List<string>();
        foreach (var kv in objs) ol.Add($"{kv.Key} x{kv.Value.n} (nearest {kv.Value.d:F1})");
        // tile types in view (are there big roots, the wood source in walls?)
        var tr = new AITileReader(server);
        var tt = new Dictionary<string, int>();
        var view = AIVision.ViewRect(me);
        for (int x = view.X0; x <= view.X1; x++) for (int y = view.Y0; y <= view.Y1; y++)
        {
            int2 t = new int2(x, y);
            foreach (var l in tr.Layers(t)) { string k = $"{l.tileType}/{l.tileset}"; tt.TryGetValue(k, out int n); tt[k] = n + 1; }
        }
        var tl = new List<string>(); foreach (var kv in tt) tl.Add($"{kv.Key}x{kv.Value}");
        AIPlayerSpikeMod.Log($"TEST-ONLY craft tile types in view: {string.Join(", ", tl)}");
        AIPlayerSpikeMod.Log($"TEST-ONLY craft objects with health in view: {string.Join(", ", ol)}");        AIPlayerSpikeMod.Reply($"[시험용] 제작대 {st.Count}개, 손 제작 {hand.Count}개");
    }
}

// Craft one recipe (count units): at a station (walk next to it first) or by hand (station = the AI itself).
// Done when the item count in the bag rises by `count`; failed if the recipe is not offered there, materials are
// short, or the bag did not change within 3 s after the request.
public class CraftSkill : AISkill, ILifeResult
{
    private AICraftSelection _recipe;
    private bool _chestsNoted;
    private readonly ObjectID _item;
    private readonly int _requested;
    private readonly Entity _station;
    private readonly string _where;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _sent;
    private float _sentAt, _stowAt = -1f;
    private int _before;
    private bool _cursorSeen;
    private readonly List<int> _preStowFactIdx = new List<int>();
    private readonly List<int> _preStowExecIdx = new List<int>();
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived { get; private set; }
    public int RequestedWork => _recipe?.Calls ?? _requested;
    public string ResultStage { get; private set; } = "미실행";
    public CraftSkill(AICraftSelection recipe)
    {
        _recipe = recipe; _item = recipe?.Item ?? ObjectID.None; _station = recipe?.Station ?? Entity.Null;
        _requested = recipe?.ExpectedOutput ?? 1; _where = recipe?.Where ?? "";
        Name = "만들기";
        string rawKey = recipe?.Key ?? "craft:missing";
        SetWorkKey(rawKey, recipe != null && !string.IsNullOrEmpty(recipe.NormalizedKey) ? FailureWorkKeyFact.Named(rawKey, recipe.NormalizedKey) : FailureWorkKeyFact.Plain(rawKey));
    }
    // Compatibility for test commands; production candidates carry the frozen recipe overload above.
    public CraftSkill(ObjectID item, int count, Entity station, string where)
    { Name = "만들기"; _item = item; _requested = math.max(1, count); _station = station; _where = where; SetWorkKey($"craft:{item}", FailureWorkKeyFact.Plain($"craft:{item}")); }
    public override bool Start(World server, Entity player, float now)
    {
        if (_recipe == null)
        {
            try
            {
                if (!AICraft.ReadRecipe(server, player, _station, _item, _requested, out _recipe, out string missing, rethrow: true))
                { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(missing, _recipe?.ShortageShape ?? missing)); return false; }
            }
            catch (Exception e)
            { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed("레시피 규칙 미확인: " + e.Message, "레시피 규칙 미확인: " + e.GetType().Name)); return false; }
        }
        var stale = AICraft.StaleFact(server, player, _recipe);
        if (stale.HasValue) { Status = SkillStatus.Failed; SetFailure(stale.Value); return false; }
        _before = AICraft.MainCount(server, player, _item);
        // S1: the output first lands on the cursor and is then moved into the main bag; without room the game drops it
        var output = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = _item, amount = 1 } };
        if (AIInventory.Destination(server, player, output, true, out int room) < 0 || room < 1) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed($"가방에 제작 결과 {_item}을(를) 받을 빈 칸·같은 물품 자리가 없음(가방이 참)")); return false; }
        Facts.Add($"requested {_recipe.Calls} craft calls; game amount {_recipe.CraftAmount}, base output {_recipe.BaseOutput}; main bag before {_before}; station {_recipe.Station}");
        ResultStage = "실행 전 검증";
        if (_station != Entity.Null)
        {
            float3 position = server.EntityManager.GetComponentData<LocalTransform>(_station).Position;
            if (math.distance(AIBody.Pos(server, player).xz, position.xz) > AICraft.StationRange)
                _walk.Start(server, player, AIBody.TileOf(position), AICraft.StationRange - 0.4f, now);
        }
        return true;
    }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!_sent)
        {
            var stale = AICraft.StaleFact(server, player, _recipe);
            if (stale.HasValue) return Finish(SkillStatus.Failed, stale.Value);
            if (_walk.Active)
            {
                float3 position = em.GetComponentData<LocalTransform>(_station).Position;
                var status = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(AIBody.Pos(server, player).xz, position.xz) <= AICraft.StationRange, holdSlot: -1);
                if (status == WalkStatus.Failed) return FinishWalkFail(_walk, "제작대로 가지 못함: ");
                if (status == WalkStatus.Arrived) _walk.Stop();
                else return walkIn;
            }
            if (!AICraft.QueueCraft(server, player, _station == Entity.Null ? player : _station, _item, _recipe.CraftAmount, out string why)) return Finish(SkillStatus.Failed, why);
            _sent = true; _sentAt = now; ResultStage = "제작 요청 접수; 결과 미확인";
            Facts.Add($"normal craft request via {why}; {_item}, amount {_recipe.CraftAmount}; no receipt yet");
            return BodyInput.Idle;
        }
        int main = AICraft.MainCount(server, player, _item);
        int received = math.max(0, main - _before);
        ObjectID cursor = AICraft.CursorItem(server, player);
        int cursorAmount = 0;
        bool matchingCursor = cursor == ObjectID.None;
        if (cursor == _item && em.HasComponent<CraftingCD>(player) && AIInventory.Read(server, player, em.GetComponentData<CraftingCD>(player).outputSlotIndex, out var output) && output.variation == 0)
        { cursorAmount = AIInventory.Quantity(output); matchingCursor = true; }
        if (!matchingCursor)
        {
            ResultStage = "선택 레시피와 다른 커서 출력; 결과 미확인";
            ObserveOnce("different-output", $"선택 레시피의 {_item}(variation0)과 다른 커서 출력 {cursor}. 다른 물품을 요청 결과로 세거나 옮기지 않음");
            return BodyInput.Idle;
        }
        int produced = received + cursorAmount;
        if (cursor == _item && cursorAmount > 0) _cursorSeen = true;
        bool consumed = AICraft.ConsumedFromPlan(server, player, _recipe, out bool hidden);
        // An inflow into a planned slot (a conveyor or another player filling the chest) can hide part of the decrease.
        // The game's Craft writes the cursor output only after it consumed the cost, so the selected output in the
        // empty-at-start cursor settles it; the fact says the decrease was not fully seen.
        // Review-2 N3: a partial inflow (the slot still went down, by less than planned) is the same case.
        if (!consumed && _cursorSeen) { consumed = true; ObserveOnce("cost-hidden", $"계획한 재료 칸의 감소가 계획량보다 적게 보임({(hidden ? "같은 물품 유입이 감소를 가림" : "같은 칸 유입이나 다른 칸 소비로 보임")}); 게임 제작은 비용을 소비한 뒤에만 시작 때 비어 있던 커서에 출력을 만들므로 커서 출력으로 소비를 확인"); }
        if (produced > 0 && consumed)
        {
            ConfirmedReceived = received;
            ConfirmedWork = math.min(_recipe.Calls, produced / math.max(1, _recipe.BaseOutput));
            if (_recipe.ChestMaterials.Count > 0 && !_chestsNoted) { _chestsNoted = true; AIBase.NoteButtonChests(server, player, _station); }   // 사실 수정: chest materials were used
            ResultStage = cursor != ObjectID.None ? "생산 확인; 커서 잔류·가방 수령 대기" : "main 가방 수령 확인";
            if (cursor != ObjectID.None)
            {
                if (_stowAt < 0f)
                {
                    _stowAt = now;
                    AICraft.StowCursorItem(server, player, out _);
                    if (ConfirmedReceived == 0) _preStowFactIdx.Add(Facts.Count);
                    Facts.Add($"produced {produced}; cursor {cursor} {cursorAmount}; normal stow request; main received {ConfirmedReceived}");
                }
                int fBefore = Facts.Count, eBefore = ExecutionObservations.Count;
                ObserveOnce("cursor:" + cursorAmount + ":" + ConfirmedReceived, $"커서 {cursor} {cursorAmount}개 잔류, main 가방 확보 {ConfirmedReceived}개. 커서 잔류를 가방 수령/완료로 세지 않음");
                if (Facts.Count > fBefore) _preStowFactIdx.Add(fBefore);
                if (ExecutionObservations.Count > eBefore) _preStowExecIdx.Add(eBefore);
                return BodyInput.Idle;
            }
            if (ConfirmedReceived > 0)
            {
                // Annotate pre-stow facts with receipt confirmation and drop pre-stow pending execution observations.
                string after = $" (넣기 전 관측; 이후 main 수령 {ConfirmedReceived} 확인)";
                for (int i = 0; i < _preStowFactIdx.Count; i++)
                {
                    int idx = _preStowFactIdx[i];
                    if (idx >= 0 && idx < Facts.Count && !Facts[idx].EndsWith(after, StringComparison.Ordinal))
                        Facts[idx] += after;
                }
                if (_preStowExecIdx.Count > 0)
                {
                    _preStowExecIdx.Sort((a, b) => b.CompareTo(a));
                    int prev = -1;
                    for (int i = 0; i < _preStowExecIdx.Count; i++)
                    {
                        int idx = _preStowExecIdx[i];
                        if (idx == prev) continue;
                        prev = idx;
                        if (idx >= 0 && idx < ExecutionObservations.Count) RemoveExecutionObservationAt(idx);
                    }
                }
                _preStowFactIdx.Clear();
                _preStowExecIdx.Clear();
                return Finish(SkillStatus.Done, $"{_item} 실제 main 가방 확보 {ConfirmedReceived}개 / 기본 예상 {_recipe.ExpectedOutput}개, 제작 작업 {ConfirmedWork}/{_recipe.Calls}회; 추가 출력은 실제 확보에 포함");
            }
        }
        // S1: the cursor was emptied by the stow request but nothing reached the main bag — the game dropped it (no room)
        if (_stowAt >= 0f && cursor == ObjectID.None && received == 0 && now - _stowAt > 1.5f)
            return Finish(SkillStatus.Failed, $"{_item} 제작 결과를 커서에서 가방으로 옮기지 못함: 가방에 자리가 없어 게임이 발밑에 떨어뜨렸을 수 있음(바닥에서 주워야 확보)");
        if (produced > 0 && !consumed) ObserveOnce("cost-unconfirmed", $"선택 출력 {_item} 증가 {produced}개 관측, 자기 요청의 실제 재료 감소 미확인. 제작 작업/수령 완료로 확정하지 않음");
        if (now - _sentAt > 3f)
        {
            int eBefore = ExecutionObservations.Count;
            ObserveOnce("pending", $"제작 요청 후 main 가방 확보 {ConfirmedReceived}개, 커서 {cursor} {cursorAmount}개. 결과 미확인; 시간만으로 강제 취소하지 않음");
            if (ConfirmedReceived == 0 && ExecutionObservations.Count > eBefore) _preStowExecIdx.Add(eBefore);
        }
        return BodyInput.Idle;
    }
    public override void Cleanup(World server) { _walk.Stop(); }
}
