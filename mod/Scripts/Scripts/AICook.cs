// AICook — cooking with the base's cooking pots (먹거리 자급 조각 3; report
// work/2026-11/2026-11-04-먹거리-자급/3-요리.md, session 코어키퍼-AI-캐릭터).
//
// Game rules (decompiled game code, including Pug.Automation.dll):
// - A cooking pot is a crafting building with CraftingCD.craftingType == Cooking (CookingPot : CraftingBuilding). It is a
//   "process auto crafter" (CraftingCD.IsProcessAutoCrafter): nobody presses a craft button. PugAutomationStartCraftSystem
//   (UpdateCraftingTimerJob) checks InventoryUtility.CanCraft on the pot's own inventory every tick and starts the
//   crafting timer (ObjectInfo.craftingTime of the recipe entry, CookedSoup 10 s) while the pot's automation is active
//   (PugAutomationCD.isActive = no ElectricityCD or enough electricity: PugAutomationInstantiateSystem :1125); the
//   crafting system then calls InventoryUtility.Craft with the pot as the main inventory.
// - CanCraft / Craft, Cooking branch (InventoryUtility.cs:1613-1745): slots 0 and 1 of the pot each hold an ingredient
//   (amount >= 1); the primary one (CookedFoodCD.GetPrimaryIngredient) has CookingIngredientCD; the result is its
//   turnsIntoFood with variation CookedFoodCD.GetFoodVariation(a, b) (the two ingredient ids), 1 per craft, one of each
//   ingredient used; the output slot (CraftingCD.outputSlotIndex) must be empty or hold the same food and variation.
//   So "cooking" = putting two ingredients into slots 0 and 1 (a client moving items into the open pot) and taking the
//   result out of the output slot later. The same client inventory moves as the chests (AIBase, 실기 통과 2026-11-04).
// - Eating cooked food (EatableSlotConsumeResultEvaluationSystem :245-274, ConditionUIExtensions.GetConditionsOnConsume):
//   the conditions are taken from [the cooked item, primary, secondary] using conditionDataWhenCooked, the largest value
//   per condition (permanent max health summed), times 1.25 / 1.5 for a rare / epic cooked item (x1.15 when both are
//   golden). The cooked prefab's own conditionData (Soup: hunger 20) is not what eating gives.
// Shared base pots: a character remembers every pot it sees, whoever placed it, and uses it; a pot another member is cooking in
// is avoided (Core/AIPotUse.cs, AICook.Share.cs).
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AICook
{
    public const int MaxPairs = 5;   // dishes per cooking round
    public const string Rule = "요리 솥 입력 칸 둘에 요리 재료를 하나씩 넣으면 솥이 저절로 요리함(한 접시 약 10초, 접시마다 두 재료를 하나씩 씀). 결과는 솥의 출력 칸에 쌓이고, 꺼내서 먹거나 가방에 둠. 서로 다른 효과는 같이 붙고, 같은 효과는 큰 쪽만 적용(영구 최대 체력만 합산)";

    // ---- per-character state (multi-AI): AIAgent.Cur's Slots[14]
    public sealed class PotMem
    {
        public ObjectID id; public int2 tile; public long seenUnix; public int goneSeen; public PotLook lastLook; public int outN; public bool busy; public bool cooking;   // lastLook: null not looked at yet; cooking: both inputs filled at the last look (요리 스크립트 검수 L3; busy: anything in)
        public PotUse avoidUse;     // the last look's judgement when another member's dish (or nobody known's) kept it from use (null usable)
        public string last => lastLook == null ? "" : lastLook.Text;
        public string avoid => avoidUse == null ? "" : avoidUse.Why;
        public PotRecord rec;       // what this character put in (null: nothing of mine in it)
        internal PotRecord prevRec; // confirmed record preserved while Putting is in flight (not serialized directly)
        internal bool putHasBase;   // true when NotePutting started on a pot with existing inputs
        internal int putBaseNA, putBaseNB, putBaseOutN;
        public bool heard;          // known from the board only (not seen by this character yet): not uploaded again
        public PotState seen;       // the slots at the last look
        internal bool MatchesId(ObjectID currentId) => id == currentId;
    }
    private sealed class State
    {
        public readonly Dictionary<int2, PotMem> pots = new Dictionary<int2, PotMem>();
        public readonly Dictionary<int2, (int outN, float t)> watch = new Dictionary<int2, (int, float)>();   // test log: output growth
        public readonly Dictionary<string, Lost> lost = new Dictionary<string, Lost>(StringComparer.Ordinal);   // pot key → what I put no longer in it, and who took it
        public readonly List<Taken> taken = new List<Taken>();   // what I took out of pots not mine (read by the pot's owner)
        public readonly List<(string item, int n)> stepOwed = new List<(string, int)>();   // taken out, not mine to keep: deposited when the cook step ends
        public int stepOwedRev = -1; public string stepOwedAt;
        public bool lastWalkNoWay; public string lastWalkNoWayWhy = ""; public string lastWalkNoWayKey = "";
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Cook);
    private static State S => StateOf(AIAgent.Cur);
    internal static bool ScriptNoWay => S.lastWalkNoWay;

    // ------------------------------------------------------------------ memory (memory.json via AIMemory)

    public static void ClearMemory() { S.pots.Clear(); S.watch.Clear(); S.lost.Clear(); S.taken.Clear(); S.stepOwed.Clear(); S.lastWalkNoWay = false; S.lastWalkNoWayWhy = ""; S.lastWalkNoWayKey = ""; }
    internal static List<PotMem> PotsNow() => new List<PotMem>(S.pots.Values);   // 기억 SQLite B6 W12: a copy for the attach snapshot (reads only)

    public static void Import(AIMemory.Data d)
    {
        for (int i = 0; d.potId != null && i < d.potId.Length && d.potXY != null && 2 * i + 1 < d.potXY.Length; i++)
        {
            var t = new int2(d.potXY[2 * i], d.potXY[2 * i + 1]);
            S.pots[t] = new PotMem { id = (ObjectID)d.potId[i], tile = t, seenUnix = d.potSeen != null && i < d.potSeen.Length ? d.potSeen[i] : 0, rec = ImportRecord(d, i), heard = d.potHeard != null && i < d.potHeard.Length && d.potHeard[i] != 0 };
        }
    }

    public static void Export(AIMemory.Data d)
    {
        var id = new List<int>(); var xy = new List<int>(); var sn = new List<long>();
        var heard = new List<int>(); var pa = new List<int>(); var va = new List<int>(); var pb = new List<int>(); var vb = new List<int>(); var dish = new List<int>(); var dv = new List<int>(); var at = new List<long>(); var batch = new List<long>();
        foreach (var p in S.pots.Values)
        {
            id.Add((int)p.id); xy.Add(p.tile.x); xy.Add(p.tile.y); sn.Add(p.seenUnix); heard.Add(p.heard ? 1 : 0);
            var r = p.rec != null ? (!p.rec.Putting ? p.rec : p.prevRec) : null;   // a move still unconfirmed falls back to prior confirmed record
            pa.Add(r?.InA ?? 0); va.Add(r?.VarA ?? 0); pb.Add(r?.InB ?? 0); vb.Add(r?.VarB ?? 0); dish.Add(r?.Dish ?? 0); dv.Add(r?.DishVar ?? 0); at.Add(r?.AtMs ?? 0); batch.Add(r?.BatchStartMs ?? 0);
        }
        d.potId = id.ToArray(); d.potXY = xy.ToArray(); d.potSeen = sn.ToArray(); d.potHeard = heard.ToArray();
        d.potPutA = pa.ToArray(); d.potPutVarA = va.ToArray(); d.potPutB = pb.ToArray(); d.potPutVarB = vb.ToArray(); d.potPutDish = dish.ToArray(); d.potPutDishVar = dv.ToArray(); d.potPutUnix = at.ToArray(); d.potPutBatch = batch.ToArray();
    }

    // the put record saved beside pot i (none: an old file, or nothing of mine in it)
    private static PotRecord ImportRecord(AIMemory.Data d, int i)
    {
        if (d.potPutUnix == null || i >= d.potPutUnix.Length || d.potPutUnix[i] <= 0) return null;
        int At(int[] a) => a != null && i < a.Length ? a[i] : 0;
        long batchStart = d.potPutBatch != null && i < d.potPutBatch.Length ? d.potPutBatch[i] : 0;
        return new PotRecord { Member = AIAgent.Cur.Name, InA = At(d.potPutA), VarA = At(d.potPutVarA), InB = At(d.potPutB), VarB = At(d.potPutVarB), Dish = At(d.potPutDish), DishVar = At(d.potPutDishVar), AtMs = d.potPutUnix[i], BatchStartMs = batchStart };
    }

    // ------------------------------------------------------------------ game data

    private static bool Bank(World server, out BlobAssetReference<PugDatabase.PugDatabaseBank> bank)
    {
        bank = default;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            return true;
        }
    }

    private static Entity Prefab(World server, ObjectID id, int variation = 0)
    {
        if (id == ObjectID.None || !Bank(server, out var bank)) return Entity.Null;
        return PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
    }

    public static bool IsDbReady(World server) => server != null && Bank(server, out _);

    private static readonly Dictionary<ObjectID, bool> _potItem = new Dictionary<ObjectID, bool>();
    public static bool IsPotItem(World server, ObjectID id)
    {
        if (id == ObjectID.None) return false;
        if (_potItem.TryGetValue(id, out bool r)) return r;
        if (server == null || !Bank(server, out _)) return false;
        r = false;
        try
        {
            var em = server.EntityManager;
            Entity p = Prefab(server, id);
            r = p != Entity.Null && em.HasComponent<CraftingCD>(p) && em.GetComponentData<CraftingCD>(p).craftingType == CraftingType.Cooking;
        }
        catch { return false; }
        _potItem[id] = r;
        return r;
    }

    public static bool IsPot(World server, Entity e)
    {
        var em = server.EntityManager;
        return em.Exists(e) && em.HasComponent<CraftingCD>(e) && em.GetComponentData<CraftingCD>(e).craftingType == CraftingType.Cooking;
    }

    // An ingredient (CookingIngredientCD on its prefab) and the dish it turns into as the primary one.
    public static bool IsIngredient(World server, ObjectID id, out ObjectID turnsInto)
    {
        turnsInto = ObjectID.None;
        try
        {
            var em = server.EntityManager;
            Entity p = Prefab(server, id);
            if (p == Entity.Null || !em.HasComponent<CookingIngredientCD>(p)) return false;
            turnsInto = em.GetComponentData<CookingIngredientCD>(p).turnsIntoFood;
            return true;
        }
        catch { return false; }
    }
    public static bool IsIngredient(World server, ObjectID id) => IsIngredient(server, id, out _);

    public static bool IsCookedFood(World server, ObjectID id, int variation)
    {
        try { var em = server.EntityManager; Entity p = Prefab(server, id, variation); return p != Entity.Null && em.HasComponent<CookedFoodCD>(p); }
        catch { return false; }
    }

    private static void ReadIngredientUpgrade(World server, EntityManager em, ObjectID id, out bool isFlower, out bool isRare, out bool isLegendary)
    {
        isFlower = false; isRare = false; isLegendary = false;
        if (id == ObjectID.None) return;
        Entity ingPrefab = Prefab(server, id, 0);
        isFlower = ingPrefab != Entity.Null && em.HasComponent<FlowerCD>(ingPrefab);
        ObjectInfo info = PugDatabase.GetObjectInfo(id);
        if (info == null) return;
        isRare = info.rarity == Rarity.Rare;
        isLegendary = info.rarity == Rarity.Legendary;
    }

    // Grants SkillID.Cooking XP and rolls bonus normal/rare/epic dishes for confirmed cooked-food output takes.
    internal static bool AwardCookingTake(World server, Entity player, ObjectID dishId, int variation, int count, out Unity.NetCode.NetworkTick lastBonusTick, out string note)
    {
        lastBonusTick = Unity.NetCode.NetworkTick.Invalid;
        note = "";
        if (server == null || count <= 0 || dishId == ObjectID.None) return false;
        var em = server.EntityManager;
        Entity prefab = Prefab(server, dishId, variation);
        if (prefab == Entity.Null || !em.HasComponent<CookedFoodCD>(prefab)) return false;

        em.CompleteAllTrackedJobs();
        Entity skillReq = em.CreateEntity();
        em.AddComponentData(skillReq, new AddSkillValueCD
        {
            entity = player,
            skillID = SkillID.Cooking,
            amount = count
        });

        int extraEffect = 0;
        if (em.HasBuffer<SummarizedConditionEffectsBuffer>(player))
        {
            var effBuf = em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true);
            int effIdx = (int)ConditionEffect.ChanceToGainExtraCookedFood;
            if (effIdx >= 0 && effIdx < effBuf.Length) extraEffect = effBuf[effIdx].value;
        }
        int rareCond = 0;
        if (em.HasBuffer<SummarizedConditionsBuffer>(player))
        {
            var condBuf = em.GetBuffer<SummarizedConditionsBuffer>(player, true);
            int condIdx = (int)ConditionID.ChanceForExtraCookedFoodToBeRare;
            if (condIdx >= 0 && condIdx < condBuf.Length) rareCond = condBuf[condIdx].value;
        }

        float extraChance = AICookSkillRules.ExtraFoodChance(extraEffect);
        float rareChance = AICookSkillRules.RareFoodChance(rareCond);
        int spawnedNormal = 0, spawnedRare = 0, spawnedEpic = 0;

        if (extraChance > 0f)
        {
            ObjectID primary = CookedFoodCD.GetPrimaryIngredientFromVariation(variation);
            ObjectID secondary = CookedFoodCD.GetSecondaryIngredientFromVariation(variation);
            ReadIngredientUpgrade(server, em, primary, out bool pFlower, out bool pRare, out bool pLeg);
            ReadIngredientUpgrade(server, em, secondary, out bool sFlower, out bool sRare, out bool sLeg);
            bool upgraded = AICookSkillRules.IsUpgradedIngredient(pFlower, pRare, pLeg, sFlower, sRare, sLeg);

            bool hasRng = em.HasComponent<RandomCD>(player);
            RandomCD rng = hasRng ? em.GetComponentData<RandomCD>(player) : default;
            bool useEntityRng = hasRng && rng.Value.state != 0u;
            Func<float> nextFloat = useEntityRng ? (Func<float>)(() => rng.Value.NextFloat()) : () => UnityEngine.Random.value;
            CookBonusCounts bonus = AICookSkillRules.RollExtraFood(count, extraChance, rareChance, upgraded, nextFloat);
            if (useEntityRng) em.SetComponentData(player, rng);

            if (bonus.Total > 0)
            {
                var cookedCd = em.GetComponentData<CookedFoodCD>(prefab);
                float3 pos = AIBody.Pos(server, player);
                if (bonus.Normal > 0 && AICraft.QueueInventoryChange(server, player, Create.CreateItem(player, 0, dishId, bonus.Normal, pos, variation), out var normalTick, out _))
                {
                    spawnedNormal = bonus.Normal;
                    if (normalTick.IsValid) lastBonusTick = normalTick;
                }
                if (bonus.Rare > 0 && cookedCd.rareVersion != ObjectID.None && IsCookedFood(server, cookedCd.rareVersion, 0)
                    && AICraft.QueueInventoryChange(server, player, Create.CreateItem(player, 0, cookedCd.rareVersion, bonus.Rare, pos, variation), out var rareTick, out _))
                {
                    spawnedRare = bonus.Rare;
                    if (rareTick.IsValid) lastBonusTick = rareTick;
                }
                if (bonus.Epic > 0 && cookedCd.epicVersion != ObjectID.None && IsCookedFood(server, cookedCd.epicVersion, 0)
                    && AICraft.QueueInventoryChange(server, player, Create.CreateItem(player, 0, cookedCd.epicVersion, bonus.Epic, pos, variation), out var epicTick, out _))
                {
                    spawnedEpic = bonus.Epic;
                    if (epicTick.IsValid) lastBonusTick = epicTick;
                }
            }
        }

        string bonusText = spawnedNormal + spawnedRare + spawnedEpic > 0
            ? $", 추가 음식 일반 {spawnedNormal}/희귀 {spawnedRare}/영웅 {spawnedEpic}"
            : "";
        note = $"요리 숙련도 요청 +{count}{bonusText}";
        AIPlayerSpikeMod.Log($"COOK: skill req +{count} ({dishId} v{variation}){bonusText}");
        return true;
    }

    // Matches a base dish ID as well as its Rare/Epic cooked variants (CookedFoodCD.rareVersion/epicVersion).
    public static bool MatchesDishVariant(World server, ObjectID baseDish, ObjectID actual)
    {
        if (baseDish == ObjectID.None || actual == ObjectID.None) return false;
        if (baseDish == actual) return true;
        try
        {
            var em = server.EntityManager;
            Entity p = Prefab(server, baseDish);
            if (p == Entity.Null || !em.HasComponent<CookedFoodCD>(p)) return false;
            var cd = em.GetComponentData<CookedFoodCD>(p);
            return cd.rareVersion == actual || cd.epicVersion == actual;
        }
        catch { return false; }
    }

    // What eating gives (the game's GetConditionsOnConsume without the player's skill bonuses): raw = the item's own
    // conditionData; cooked = conditionDataWhenCooked of [dish, primary, secondary], largest per condition, x rarity.
    public static Dictionary<ConditionID, int> Effects(World server, ObjectID food, int variation, bool cooked)
    {
        var res = new Dictionary<ConditionID, int>();
        if (!Bank(server, out var bank)) return res;
        var em = server.EntityManager;
        var list = new List<(ObjectID id, int v)> { (food, variation) };
        float mult = 1f;
        if (cooked)
        {
            ObjectID a = CookedFoodCD.GetPrimaryIngredientFromVariation(variation), b = CookedFoodCD.GetSecondaryIngredientFromVariation(variation);
            list.Add((a, 0)); list.Add((b, 0));
            ObjectInfo info = PugDatabase.GetObjectInfo(food, variation) ?? PugDatabase.GetObjectInfo(food);
            if (info != null) mult = info.rarity == Rarity.Rare ? 1.25f : info.rarity == Rarity.Epic ? 1.5f : 1f;
            if (CookedFoodCD.IngredientShouldBePrimary(a) && CookedFoodCD.IngredientShouldBePrimary(b)) mult *= 1.15f;
        }
        foreach (var it in list)
        {
            Entity p = PugDatabase.GetPrimaryPrefabEntity(it.id, bank, it.v);
            if (p == Entity.Null || !em.HasBuffer<GivesConditionsWhenConsumedBuffer>(p)) continue;
            var buf = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(p, true);
            for (int i = 0; i < buf.Length; i++)
            {
                var cd = cooked ? buf[i].conditionDataContainer.conditionDataWhenCooked : buf[i].conditionDataContainer.conditionData;
                if (cd.conditionID == ConditionID.None) continue;
                bool perm = cd.conditionID == ConditionID.IncreasedMaxHealthPermanent;
                int v = perm ? cd.value : (int)math.round(cd.value * mult);
                if (!res.TryGetValue(cd.conditionID, out int had)) res[cd.conditionID] = v;
                else if (perm) res[cd.conditionID] = had + v;
                else if (had < v) res[cd.conditionID] = v;
            }
        }
        return res;
    }

    // Hunger from eating a cooked dish (AIFood.HungerAdd uses it for cooked food).
    public static bool TryCookedHunger(World server, ObjectID id, int variation, out int hunger)
    {
        hunger = 0;
        if (!IsCookedFood(server, id, variation)) return false;
        Effects(server, id, variation, true).TryGetValue(ConditionID.HungerAddition, out hunger);
        return true;
    }

    private static string EffectsText(Dictionary<ConditionID, int> e, bool skipHunger)
    {
        var parts = new List<string>();
        foreach (var kv in e) if (!(skipHunger && kv.Key == ConditionID.HungerAddition)) parts.Add($"{kv.Key} {kv.Value}");
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    // A pair of ingredients from the bag and what the dish gives compared with eating the two raw.
    public sealed class Pair
    {
        public ObjectID a, b, dish; public int variation, n, cookedHunger, rawA, rawB, buffCount; public string why = ""; public bool better;
        public Dictionary<ConditionID, int> cooked;
        public string Text => $"{a}+{b} → {dish} 한 접시 배고픔 +{cookedHunger}(날로 둘 먹으면 +{rawA + rawB}), 다른 효과 [{EffectsText(cooked, true)}], {n}접시까지";
    }

    public static Pair Predict(World server, ObjectID a, ObjectID b)
    {
        ObjectID prim = CookedFoodCD.GetPrimaryIngredient(a, b);
        if (!IsIngredient(server, prim, out ObjectID dish) || dish == ObjectID.None) return null;
        int variation = CookedFoodCD.GetFoodVariation(a, b);
        var cooked = Effects(server, dish, variation, true);
        cooked.TryGetValue(ConditionID.HungerAddition, out int ch);
        var p = new Pair { a = a, b = b, dish = dish, variation = variation, cooked = cooked, cookedHunger = ch, rawA = AIFood.HungerAdd(server, a, 0), rawB = AIFood.HungerAdd(server, b, 0) };
        // better: no hunger lost against eating both raw, or as much hunger as the better raw one plus a stronger effect
        var ra = Effects(server, a, 0, false); var rb = Effects(server, b, 0, false);
        var condTable = ConditionsTable.GetTable();
        bool stronger = false;
        int buffCount = 0;
        foreach (var kv in cooked)
        {
            if (kv.Key == ConditionID.HungerAddition) continue;
            if (kv.Value > 0 && !(condTable != null && condTable.GetConditionInfo(kv.Key).isNegative))
                buffCount++;
            if (!stronger)
            {
                ra.TryGetValue(kv.Key, out int x); rb.TryGetValue(kv.Key, out int y);
                if (kv.Value > math.max(x, y)) stronger = true;
            }
        }
        p.buffCount = buffCount;
        if (ch >= p.rawA + p.rawB) { p.better = true; p.why = "날로 둘 먹는 것보다 배고픔이 같거나 많음"; }
        else if (ch >= math.max(p.rawA, p.rawB) && stronger) { p.better = true; p.why = "배고픔은 날로 둘보다 적지만 효과가 더 셈"; }
        else p.why = "날로 먹는 편이 나음";
        return p;
    }

    // The best better pair in the bag (null when none), ordered by AIReportWorld.CookPairBefore.
    public static Pair BestPair(World server, Entity player)
    {
        var counts = AIBody.InventoryCounts(server, player);
        var ing = new List<(ObjectID id, int n)>();
        foreach (var kv in counts) if (kv.Value > 0 && IsIngredient(server, kv.Key)) ing.Add((kv.Key, kv.Value));
        ing.Sort((x, y) => string.CompareOrdinal(x.id.ToString(), y.id.ToString()));
        Pair best = null;
        for (int i = 0; i < ing.Count; i++)
            for (int j = i; j < ing.Count; j++)
            {
                int n = i == j ? ing[i].n / 2 : math.min(ing[i].n, ing[j].n);
                if (n <= 0) continue;
                var p = Predict(server, ing[i].id, ing[j].id);
                if (p == null || !p.better) continue;
                p.n = math.min(n, MaxPairs);
                if (best == null || PairBefore(p, best)) best = p;
            }
        return best;
    }

    public static string IngredientsText(World server, Entity player)
    {
        var parts = new List<string>();
        foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0 && IsIngredient(server, kv.Key)) parts.Add($"{kv.Key} {kv.Value}");
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    // ------------------------------------------------------------------ pots in view (known pots and the judgement: AICook.Share.cs)

    public sealed class PotView
    {
        public Entity entity; public ObjectID id; public float3 pos; public int2 tile; public float dist;
        public ObjectID inA, inB, outId; public int nA, nB, inVarA, inVarB, outN, outVar, outIdx; public float timeLeft = -1f;
        public bool Cooking => nA > 0 && nB > 0;
        public bool Empty => nA == 0 && nB == 0;
        public PotLook Look => new PotLook { Id = id.ToString(), X = tile.x, Y = tile.y, Dist = dist, InA = inA.ToString(), NA = nA, InB = inB.ToString(), NB = nB, OutId = outId.ToString(), OutN = outN, TimeLeft = timeLeft };
        public string Text => Look.Text;
    }

    private static PotView Read(World server, Entity e, float3 me)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(e) || !em.HasComponent<LocalTransform>(e) || !em.HasComponent<ObjectDataCD>(e)) return null;
        var cc = em.GetComponentData<CraftingCD>(e);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        float3 p = em.GetComponentData<LocalTransform>(e).Position;
        var v = new PotView { entity = e, id = em.GetComponentData<ObjectDataCD>(e).objectID, pos = p, tile = AIBody.TileOf(p), dist = math.distance(me.xz, p.xz), outIdx = cc.outputSlotIndex };
        if (buf.Length > 0) { v.inA = buf[0].objectID; v.nA = v.inA == ObjectID.None ? 0 : buf[0].amount; v.inVarA = buf[0].variation; }
        if (buf.Length > 1) { v.inB = buf[1].objectID; v.nB = v.inB == ObjectID.None ? 0 : buf[1].amount; v.inVarB = buf[1].variation; }
        if (cc.outputSlotIndex >= 0 && cc.outputSlotIndex < buf.Length) { v.outId = buf[cc.outputSlotIndex].objectID; v.outN = v.outId == ObjectID.None ? 0 : buf[cc.outputSlotIndex].amount; v.outVar = buf[cc.outputSlotIndex].variation; }
        if (em.HasBuffer<CraftingTimerSlotBuffer>(e))
        {
            var tb = em.GetBuffer<CraftingTimerSlotBuffer>(e, true);
            for (int i = 0; i < tb.Length; i++) if (tb[i].timeLeftToCraft > 0f) { v.timeLeft = tb[i].timeLeftToCraft; break; }
        }
        return v;
    }

    public static List<PotView> PotsInView(World server, Entity player)
    {
        var res = new List<PotView>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CraftingCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (em.HasComponent<PlayerGhost>(e)) continue;
                if (em.GetComponentData<CraftingCD>(e).craftingType != CraftingType.Cooking) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var v = Read(server, e, me);
                if (v != null) res.Add(v);
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    // PlaceSkill: a pot that came up beside the character right after it placed one (seen at once, before the next look).
    public static void NotePlaced(World server, Entity e)
    {
        var em = server.EntityManager;
        float3 p = em.GetComponentData<LocalTransform>(e).Position;
        var t = AIBody.TileOf(p);
        var id = em.GetComponentData<ObjectDataCD>(e).objectID;
        S.pots[t] = new PotMem { id = id, tile = t, seenUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        AIMemory.MarkDirty();
        AIPlayerSpikeMod.Log($"COOK: pot {id} placed at ({t.x},{t.y}) by {AIAgent.Cur.Name}, {math.distance((float2)t, (float2)AIBase.BaseTile):F0} tiles from base; remembered");
    }

    // Called from AIMemory.Observe (about once per second): every pot in view is remembered (whoever placed it) and its slots
    // refresh what was seen; a known pot whose tile is in view without it on two observations in a row is forgotten. My put
    // record goes when my dish is no longer in the pot (AIPotUse.MineGone): taken out by someone else, its words wait for my
    // cook step (LostNote). Logs output growth (cook time, test plan).
    public static void Observe(World server, Entity player, float3 pos, long unix) => Observe(server, player, pos, unix, null);

    internal static void Observe(World server, Entity player, float3 pos, long unix, AIMemoryChanges changes)
    {
        var s = S;
        var inView = new Dictionary<int2, PotView>();
        foreach (var v in PotsInView(server, player)) inView[v.tile] = v;
        foreach (var v in inView.Values)
            if (!s.pots.ContainsKey(v.tile))
            {
                s.pots[v.tile] = new PotMem { id = v.id, tile = v.tile, seenUnix = unix };
                AIMemory.MarkDirty();
                AIPlayerSpikeMod.Log($"COOK: pot {v.id} seen at ({v.tile.x},{v.tile.y}); remembered");
            }
        HearBoardPots(s);
        float now = Time.realtimeSinceStartup;
        foreach (var t in new List<int2>(s.pots.Keys))
        {
            var m = s.pots[t];
            if (inView.TryGetValue(t, out var v) && Known(v) != null)
            {
                if (unix - m.seenUnix >= 30) AIMemory.MarkDirty();
                var before = m.seen; bool beforeKnown = m.last != "";
                m.seenUnix = unix; m.goneSeen = 0; m.heard = false; m.lastLook = v.Look; m.outN = v.outN; m.busy = !v.Empty; m.cooking = v.Cooking; m.seen = PotStateOf(v);
                SeeRecord(m, v, before, beforeKnown);
                m.avoidUse = PotUse.AvoidCopy(UseOf(v));
                changes?.SawStation(t, v.id, v.entity);
                if (s.watch.TryGetValue(t, out var w))
                {
                    if (v.outN > w.outN) AIPlayerSpikeMod.Log($"COOK: pot ({t.x},{t.y}) output {v.outId} {w.outN}->{v.outN} ({now - w.t:F1}s since the last change); inputs [{v.inA} {v.nA}, {v.inB} {v.nB}]");
                    if (v.outN != w.outN) s.watch[t] = (v.outN, now);
                }
                else s.watch[t] = (v.outN, now);
                continue;
            }
            if (!AIVision.CanSee(pos, t)) continue;
            if (++m.goneSeen >= 2)
            {
                Forget(t, "seen gone from its tile (broken or picked up)");
                changes?.LostStation(t, m.id);
            }
        }
    }

    public static void Forget(int2 t, string why)
    {
        if (!S.pots.TryGetValue(t, out var m)) return;
        S.pots.Remove(t); S.watch.Remove(t);
        AIMemory.MarkDirty();
        NoteBoardGone(m);
        AIPlayerSpikeMod.Log($"COOK: pot {m.id} at ({t.x},{t.y}) {why}; forgotten");
    }

    private static ObjectID PotItem(World server)
    {
        // the pot the AI can make: CookingPot (basic workbench, Wood 2 + CopperBar 4); checked against game data
        return IsPotItem(server, ObjectID.CookingPot) ? ObjectID.CookingPot : ObjectID.None;
    }

    // ------------------------------------------------------------------ goal

    // Preparation path (AIBrain.WantedItems): a pot to make when the cook goal has a better pair, no pot is known in a shared base
    // and none is in the bag.
    public static List<(ObjectID id, string why)> ToolTargets(World server, Entity player)
    {
        var res = new List<(ObjectID, string)>();
        if (AIBrain.Goal.kind != GoalKind.Cook || KnowsAnyPot()) return res;
        ObjectID pi = PotItem(server);
        if (pi == ObjectID.None) return res;
        AIBody.InventoryCounts(server, player).TryGetValue(pi, out int have);
        if (have > 0 || BestPair(server, player) == null) return res;
        res.Add((pi, "기지에 아는 요리 솥이 없음"));
        return res;
    }

    public static bool GoalDone(World server, Entity player, out string text)
    {
        text = "";
        if (AIBody.Current is CookSkill && AIBody.Current.Status == SkillStatus.Running) return false;
        // review 고칠 것-2 (2026-11-08): a step with a mode (put/fill/take/wait and its count) is done by AILife's confirmed
        // work against the requested count, never by the pot-management observation below
        if (!string.IsNullOrEmpty(AIBrain.Goal.mode)) { bool done = AILife.ExplicitDone(AIBrain.Goal, "요리", out text); if (done) MarkStepOwedNow(); return done; }
        // A step without a mode: the pot-management observation (nothing more to cook now).
        if (CanCook(server, player) == null) return false;
        text = $"지금 요리할 수 있는 재료 짝·꺼낼 결과가 없음(가방 재료: {IngredientsText(server, player)}); 솥 관리 할 일이 남지 않음";
        MarkStepOwedNow();
        return true;
    }

    public static string StallNote(World server, Entity player)
    {
        var best = BestPair(server, player);
        // what I put taken out of a pot by someone else: who took it (and where to look when it went to a chest or nobody is known), in
        // the stalled words (the decision model's step; the ① rules end it blocked with these words: C9-남이가져감 / C9-상자에서찾기)
        var goal = AILife.ForGoal(AIBrain.Goal); string mode = goal?.Mode ?? "";
        string lost = (mode == "take" || mode == "") && LostNote(goal?.Where ?? "", mode == "take" ? goal?.Item ?? "" : "", out string words, out _) ? words + ". " : "";
        return lost + $"아는 솥 {S.pots.Count}개[{string.Join("; ", new List<PotMem>(S.pots.Values).ConvertAll(MemText))}], 가방 재료 {IngredientsText(server, player)}, 나은 짝 {(best == null ? "없음" : best.Text)}, 준비: {AIBrain.PrepNote}";
    }
    // a remembered pot in words: its last look, and why it is avoided when another member's dish keeps it
    private static string MemText(PotMem m) => $"({m.tile.x},{m.tile.y}) {(m.last == "" ? "상태 모름" : m.last)}{(m.avoid == "" ? "" : " — " + m.avoid)}";

    // ------------------------------------------------------------------ candidates (added to the craft list in BuildCandidates)

    // No pot known in a shared base: place one from the bag at base (making one is the preparation path's step).
    private static List<AICandidate> PlaceCandidates(World server, Entity player, AIObservation o)
    {
        var res = new List<AICandidate>();
        if (BestPair(server, player) == null) return res;
        ObjectID pi = PotItem(server);
        AIBody.InventoryCounts(server, player).TryGetValue(pi, out int have);
        if (pi != ObjectID.None && have > 0)
            AIPlaceSpot.AddUnique(res, AIPlaceSpot.Candidates(server, player, pi, "요리 솥 놓기",
                $"까닭: 기지에 아는 요리 솥이 없음, 기지 {AIBase.BaseText} 안({AIBase.BaseDist(o.pos):F0}칸). 놓인 솥이 보이는지로 확인.", true, out _));   // no spot: the reason goes to the blocked targets (AIPlaceSpot.TakeNoSpot)
        if (res.Count > 0) AIPlayerSpikeMod.Log($"COOK: candidates {res.Count}: {string.Join(" | ", res.ConvertAll(c => c.key))}");
        return res;
    }

    // A request-time snapshot. Tree leaves and fully specified goals use this exact same producer.
    public sealed class Selection
    {
        public Entity Pot;
        public string Mode, Key, NormalizedKey, Where;
        public ObjectID A, B, Output;
        public int VarA, VarB, OutputVariation, SlotA = -1, SlotB = -1, Amount, OutputSlot;
        public int TargetSlot = -1;   // fill: the pot input slot receiving the ingredient (0 or 1); clear: the input slot emptied into the bag
        public ContainedObjectsBuffer SourceA, SourceB, InputA, InputB, BeforeOutput;
        public int2 Tile; public ObjectID PotId;   // the pot (its memory and put records)
        public bool Clearout;   // a take / clear that empties a pot this step needs (no progress of the step)
        public bool Keep;       // a clearout's items go to the bag for use (else to a shared chest)
        public bool FromOther;  // a take or clearout of what is not this member's own dish (noted for the pot's owner to read)
        public bool HasOtherOwner; // a co-cooked take where another active-batch member also holds a confirmed record
    }
    private static string IngredientKey(ObjectID id, int variation) => id + "#v" + variation;
    private static bool IngredientMatches(string selector, ObjectID id, int variation) =>
        string.IsNullOrEmpty(selector) || selector == "all" || selector == id.ToString() || selector == IngredientKey(id, variation);
    private static string PotKey(PotView p) => $"pot:{p.id}@{p.tile.x},{p.tile.y}";
    private static string PotKey(PotMem p) => $"pot:{p.id}@{p.tile.x},{p.tile.y}";
    private static List<(int slot, ContainedObjectsBuffer item)> Ingredients(World w, Entity p)
    {
        var result = new List<(int, ContainedObjectsBuffer)>();
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
            if (AIInventory.Read(w, p, i, out var x) && x.amount > 0 && IsIngredient(w, x.objectID)) result.Add((i, x));
        return result;
    }
    // the names of the cooking ingredients in the bag
    internal static HashSet<string> BagIngredients(World w, Entity p)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var x in Ingredients(w, p)) names.Add(x.item.objectID.ToString());
        return names;
    }
    private static (int slot, ContainedObjectsBuffer item) Source(World w, Entity p, string selector, int skipSlot = -1)
    {
        var best = (-1, default(ContainedObjectsBuffer)); int n = -1;
        foreach (var x in Ingredients(w, p))
            if (x.slot != skipSlot && IngredientMatches(selector, x.item.objectID, x.item.variation) && x.item.amount > n) { best = x; n = x.item.amount; }
        return best;
    }
    // Each input move keeps one exact source. For a repeated ingredient, a second stack can supply input1.
    private static (int slot, ContainedObjectsBuffer item) Partner(World w, Entity p, (int slot, ContainedObjectsBuffer item) a, string selector)
    {
        var b = Source(w, p, selector);
        if (a.slot < 0 || b.slot != a.slot) return b;
        var other = Source(w, p, selector, a.slot);
        return other.slot >= 0 && math.min(a.item.amount, other.item.amount) > a.item.amount / 2 ? other : b;
    }
    private static int SlotRoom(World w, Entity e, int slot, ContainedObjectsBuffer incoming)
    {
        var em = w.EntityManager;
        if (!AIInventory.Read(w, e, slot, out var existing) || AIInventory.SlotAllows(w, e, slot, incoming) != null || !em.HasBuffer<InventoryBuffer>(e)) return 0;
        foreach (var inv in em.GetBuffer<InventoryBuffer>(e, true))
        {
            if (slot < inv.startIndex || slot >= inv.startIndex + inv.size || inv.objectsGetLockedInPlace) continue;
            int cap = AIInventory.Info(incoming)?.isStackable == true && !inv.canOnlyContainOneItemPerSlot ? 9999 : 1;
            if (existing.objectID == ObjectID.None) return cap;
            return AIInventory.Identity(existing, incoming) ? math.max(0, cap - AIInventory.Quantity(existing)) : 0;
        }
        return 0;
    }
    private static int MainRoom(World w, Entity p, ContainedObjectsBuffer x)
    {
        int room = 0;
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++) room += SlotRoom(w, p, i, x);
        return room;
    }
    internal static int MainCount(World w, Entity p, ObjectID id, int variation)
    {
        int count = 0;
        foreach (int i in AIInventory.CarriedSlots(w, p))   // main + worn pouches: a take/clear can land in a pouch (review L13)
            if (AIInventory.Read(w, p, i, out var x) && x.objectID == id && x.variation == variation) count += AIInventory.Quantity(x);
        return count;
    }
    private static bool CountlessPutSatisfied(LifeSelection s)
        => s != null && s.MatchesGoal && s.Goal is AIGoal g && g.count <= 0
           && (g.mode == "put" || g.mode == "fill")
           && AILife.ConfirmedWork(g) >= MaxPairs;

    public static AICandidate ExactCandidate(World w, Entity p, AIObservation o, string currentKey, LifeSelection s)
        => ExactCandidateCore(w, p, o, currentKey, s, checkWalk: true);

    private static AICandidate ExactCandidateCore(World w, Entity p, AIObservation o, string currentKey, LifeSelection s, bool checkWalk)
    {
        if (s == null || AILife.RequestSatisfied(s) || CountlessPutSatisfied(s) || string.IsNullOrEmpty(s.Mode) || string.IsNullOrEmpty(s.Where)) return null;
        var own = FirstKnownPotInView(w, p, s.Where);
        if (own == null)
        {
            if (s.Mode == "put" && !HasBagPutPair(w, p, s.Item, s.Second)) return null;
            if (s.Mode == "fill" && !HasBagFillIngredient(w, p, s.Item)) return null;
            var mem = KnownPots().Find(m => PotKey(m) == s.Where);
            if (!IsOffscreenPotEligible(w, p, mem, s.Where, s.Mode, better: false, s.Item, s.Second)) return null;
            return MemoryWalk(w, p, o, mem, s);
        }
        // a pot another member is cooking a different pair in (or sending into) is not used; a clearout empties the output or a
        // stalled input of a pot this step needs (AICook.Share.cs)
        bool clearout = s.Mode == "clearout";
        string mode = clearout ? (s.Item == "out" ? "take" : "clear") : s.Mode;
        if (s.Mode != "put" && !Allows(own, s.Mode)) return null;
        if (s.Mode == "wait")
        {
            // 요리 스크립트 (2026-11-14, 실기 L8 t=3854~3878): the wait page of a pot that finished with output was a dead end
            // (back / root / close only) and the model went back and forth 50 times under a cook take. When the goal is a take
            // of what the pot holds, the page gives that take (bound to the goal: its count counts); otherwise nothing, as before
            // (under a wait goal the output is left to the take step that follows it).
            if (!own.Cooking)
            {
                if (own.outN <= 0) return null;
                var take = s.Copy(); take.Mode = "take"; take.Item = IngredientKey(own.outId, own.outVar);
                take = AILife.Resolve(take);
                return take.MatchesGoal ? ExactCandidateCore(w, p, o, currentKey, take, checkWalk) : null;
            }
            int sec = math.clamp((int)math.ceil(math.max(0f, own.timeLeft)), 1, 5);
            string key = $"cookwait:{own.entity.Index}:{own.entity.Version}";
            return new AICandidate { kind = "cookwait", key = key, entity = own.entity, tile = own.tile, waitSeconds = sec, life = s.Copy() };
        }
        if (mode != "put" && mode != "fill" && mode != "take" && mode != "clear") return null;
        var x = new Selection
        {
            Pot = own.entity, Mode = mode, Where = PotKey(own), OutputSlot = own.outIdx, Tile = own.tile, PotId = own.id,
            Clearout = clearout, Keep = clearout && s.Second == "keep",
            FromOther = (clearout || mode == "take") && !OutputMine(own),
            HasOtherOwner = !clearout && mode == "take" && HasOtherOutputOwner(own),
        };
        if (!AIInventory.Read(w, own.entity, 0, out x.InputA) || !AIInventory.Read(w, own.entity, 1, out x.InputB) || !AIInventory.Read(w, own.entity, own.outIdx, out x.BeforeOutput)) return null;
        int requested = s.RequestedCount, available, sourceAvailable;
        bool reversed = false;
        Pair pair = null;
        if (mode == "take")
        {
            if (own.outN <= 0 || !clearout && !IngredientMatches(s.Item, own.outId, own.outVar)) return null;
            x.Output = own.outId; x.OutputVariation = own.outVar;
            available = math.min(own.outN, MainRoom(w, p, x.BeforeOutput));
            sourceAvailable = available;
            x.Amount = math.min(requested > 0 ? requested : own.outN, available);
        }
        else if (mode == "clear")
        {
            // An input slot emptied back into the bag (an asymmetric leftover, a wrong or foreign ingredient). Normal UI move.
            x.TargetSlot = s.Item == "slot0" ? 0 : s.Item == "slot1" ? 1 : -1;
            if (x.TargetSlot < 0) return null;
            var input = x.TargetSlot == 0 ? x.InputA : x.InputB;
            int inputCount = AIInventory.Quantity(input);
            if (inputCount <= 0) return null;
            x.Output = input.objectID; x.OutputVariation = input.variation;
            available = math.min(inputCount, MainRoom(w, p, input));
            sourceAvailable = available;
            x.Amount = math.min(requested > 0 ? requested : inputCount, available);
        }
        else
        {
            if (string.IsNullOrEmpty(s.Item) || mode == "put" && string.IsNullOrEmpty(s.Second) || mode == "fill" && own.Empty) return null;
            if (mode == "put")
            {
                (int slot, ContainedObjectsBuffer item) a, b;
                if (own.Cooking)
                {
                    bool direct = IngredientMatches(s.Item, own.inA, own.inVarA) && IngredientMatches(s.Second, own.inB, own.inVarB);
                    reversed = !direct && IngredientMatches(s.Item, own.inB, own.inVarB) && IngredientMatches(s.Second, own.inA, own.inVarA);
                    if (!direct && !reversed) return null;
                    a = Source(w, p, IngredientKey(own.inA, own.inVarA));
                    if (a.slot < 0) return null;
                    b = Partner(w, p, a, IngredientKey(own.inB, own.inVarB));
                }
                else
                {
                    a = Source(w, p, s.Item);
                    if (a.slot < 0) return null;
                    b = Partner(w, p, a, s.Second);
                }
                if (b.slot < 0) return null;
                if (!AIPotUse.AllowsPut(UseOf(own), PotStateOf(own), (int)a.item.objectID, a.item.variation, (int)b.item.objectID, b.item.variation, out bool swapped) || swapped) return null;
                x.A = a.item.objectID; x.VarA = a.item.variation; x.SourceA = a.item; x.SlotA = a.slot;
                x.B = b.item.objectID; x.VarB = b.item.variation; x.SourceB = b.item; x.SlotB = b.slot;
                pair = Predict(w, x.A, x.B); if (pair == null) return null;
                sourceAvailable = x.SlotA == x.SlotB ? a.item.amount / 2 : math.min(a.item.amount, b.item.amount);
                available = x.A == x.B && x.VarA == x.VarB ? MainCount(w, p, x.A, x.VarA) / 2
                    : math.min(MainCount(w, p, x.A, x.VarA), MainCount(w, p, x.B, x.VarB));
                available = math.min(available, math.min(SlotRoom(w, own.entity, 0, a.item), SlotRoom(w, own.entity, 1, b.item)));
            }
            else
            {
                var a = Source(w, p, s.Item); if (a.slot < 0) return null;
                x.A = a.item.objectID; x.VarA = a.item.variation; x.SourceA = a.item; x.SlotA = a.slot;
                // fill: the empty input slot when only the other one holds an ingredient (either side), or a top-up of the
                // input slot that already holds this exact ingredient while both hold one (cooking continues with more pairs).
                bool topUp = own.nA > 0 && own.nB > 0;
                if (!topUp) x.TargetSlot = own.nA > 0 ? 1 : 0;
                else
                {
                    bool sameA = AIInventory.Identity(x.InputA, a.item), sameB = AIInventory.Identity(x.InputB, a.item);
                    x.TargetSlot = sameA && sameB ? (own.nA <= own.nB ? 0 : 1) : sameA ? 0 : sameB ? 1 : -1;
                    if (x.TargetSlot < 0) return null;
                }
                pair = x.TargetSlot == 0 ? Predict(w, x.A, own.inB) : Predict(w, own.inA, x.A); if (pair == null) return null;
                int other = x.TargetSlot == 0 ? own.nB : own.nA;
                sourceAvailable = a.item.amount;
                available = math.min(MainCount(w, p, x.A, x.VarA), SlotRoom(w, own.entity, x.TargetSlot, a.item));
                if (!topUp) available = math.min(other, available);
            }
            if (own.outN > 0 && (own.outId != pair.dish || own.outVar != pair.variation)) return null;
            available = math.min(available, 9999 - own.outN);
            pair.n = available;
            bool countlessExplicit = s.MatchesGoal && s.Goal is AIGoal gg && gg.count <= 0 && (gg.mode == "put" || gg.mode == "fill");
            int target;
            if (requested > 0) target = requested;
            else if (countlessExplicit)
            {
                target = MaxPairs - AILife.ConfirmedWork(s.Goal as AIGoal);
                if (target <= 0) return null;
            }
            else target = MaxPairs;
            x.Amount = math.min(target, math.min(available, sourceAvailable));
            x.Output = pair.dish; x.OutputVariation = pair.variation;
        }
        if (x.Amount <= 0) return null;
        if (checkWalk && !CanReachVisiblePotWalkOnly(w, p, own.id, own.tile))
            return VisiblePotWalk(w, p, own, s);
        string keyMode = clearout ? "clearout" : x.Mode;
        x.Key = $"cook:{keyMode}:{x.Pot.Index}:{x.Pot.Version}:{x.A}:{x.VarA}:{x.SlotA}:{x.B}:{x.VarB}:{x.SlotB}:{x.Output}:{x.OutputVariation}:t{x.TargetSlot}:n{x.Amount}";
        x.NormalizedKey = $"cook:{keyMode}:#:#:{x.A}:#:#:{x.B}:#:#:{x.Output}:#:t#:n#";
        var binding = s.Copy(); binding.OfferedCount = x.Amount;
        bool receive = x.Mode == "take" || x.Mode == "clear";
        ObjectID candItem = receive ? x.Output : (reversed ? x.B : x.A);
        int candVar = receive ? x.OutputVariation : (reversed ? x.VarB : x.VarA);
        ObjectID candSecond = reversed ? x.A : x.B;
        if (clearout)
            return new AICandidate { kind = "cook", key = x.Key, entity = own.entity, tile = own.tile, actionMode = "clearout", itemId = x.Output, itemVariation = x.OutputVariation, itemCount = x.Amount, progress = false, life = binding, cook = x };
        return new AICandidate { kind = "cook", key = x.Key, entity = own.entity, tile = own.tile, actionMode = x.Mode, itemId = candItem, itemVariation = candVar, secondItemId = candSecond, itemCount = x.Amount, progress = s.MatchesGoal, life = binding, cook = x };
    }

    // Returns true when an in-view cooking pot is within ChestReach or reachable by a usable direct walk-only route.
    internal static bool CanReachVisiblePotWalkOnly(World w, Entity p, ObjectID potId, int2 tile)
    {
        float dist = math.distance(AIBody.Pos(w, p).xz, (float2)tile);
        if (dist <= AIBase.ChestReach) return true;
        var stands = AICraft.DirectWalkStandsFor(w, p, potId, tile, AIBase.ChestReach);
        return stands.Count > 0 && AIBrain.CanUseApproachPlan(AIApproach.FirstCached(w, p, stands, out _, out _, walkOnly: true));
    }

    private static AICandidate VisiblePotWalk(World w, Entity p, PotView own, LifeSelection s)
    {
        if (!AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = own.id, tile = own.tile }, out int2 st, out _, out string rejectWhy))
        {
            S.lastWalkNoWay = true;
            if (string.IsNullOrEmpty(S.lastWalkNoWayWhy))
            {
                S.lastWalkNoWayWhy = $"솥 ({own.tile.x},{own.tile.y})로 갈 길 없음({rejectWhy})";
                S.lastWalkNoWayKey = PotKey(own);
            }
            return null;
        }
        var move = AIApproach.WalkCandidate(st, PotWalkLabel, false, WalkTargetKind.CookPot);
        move.life = s.Copy();
        return move;
    }

    // A known pot remembered out of view: the walk beside it (its state is not known now; chosen again on arrival). null when
    // its tile is in view (then it is gone or not seen yet) or there is no way.
    private static AICandidate MemoryWalk(World w, Entity p, AIObservation o, PotMem memory, LifeSelection s)
    {
        if (memory == null || AIVision.CanSee(o.pos, memory.tile)) return null;
        if (!AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = memory.id, tile = memory.tile }, out int2 st, out _, out string rejectWhy))
        {
            S.lastWalkNoWay = true;
            if (string.IsNullOrEmpty(S.lastWalkNoWayWhy))
            {
                S.lastWalkNoWayWhy = $"솥 ({memory.tile.x},{memory.tile.y})로 갈 길 없음({rejectWhy})";
                S.lastWalkNoWayKey = PotKey(memory);
            }
            return null;
        }
        var move = AIApproach.WalkCandidate(st, PotWalkLabel, false, WalkTargetKind.CookPot);
        move.life = s.Copy(); return move;
    }
    public const string PotWalkLabel = "요리 솥";

    private static bool HasBagPutPair(World w, Entity p, string itemA, string itemB)
    {
        var ings = Ingredients(w, p);
        if (ings.Count == 0) return false;
        for (int i = 0; i < ings.Count; i++)
        {
            var a = ings[i];
            if (!IngredientMatches(itemA, a.item.objectID, a.item.variation)) continue;
            for (int j = 0; j < ings.Count; j++)
            {
                var b = ings[j];
                if (!IngredientMatches(itemB, b.item.objectID, b.item.variation)) continue;
                if (a.slot == b.slot && a.item.amount < 2) continue;
                if (Predict(w, a.item.objectID, b.item.objectID) != null) return true;
            }
        }
        return false;
    }

    private static bool HasBagFillIngredient(World w, Entity p, string item)
    {
        var ings = Ingredients(w, p);
        for (int i = 0; i < ings.Count; i++)
            if (IngredientMatches(item, ings[i].item.objectID, ings[i].item.variation) && ings[i].item.amount > 0)
                return true;
        return false;
    }

    // Returns a specific ingredient-shortage reason when the requested cook put/fill combination cannot be formed from the bag.
    internal static string RequestedMaterialShortWhy(World w, Entity p, LifeSelection goal)
    {
        if (goal == null) return "";
        string mode = goal.Mode ?? "";
        if (mode == "put" && !HasBagPutPair(w, p, goal.Item, goal.Second))
        {
            bool hasA = !string.IsNullOrEmpty(goal.Item), hasB = !string.IsNullOrEmpty(goal.Second);
            if (hasA && hasB) return $"요청한 재료 조합({goal.Item} + {goal.Second})이 가방에 부족해 요리할 수 없음";
            if (hasA || hasB) return $"요청한 재료({(hasA ? goal.Item : goal.Second)})로 만들 수 있는 재료 짝이 가방에 부족함";
            return "가방에 요리할 수 있는 재료 짝이 부족함";
        }
        if (mode == "fill" && !HasBagFillIngredient(w, p, goal.Item))
            return !string.IsNullOrEmpty(goal.Item)
                ? $"요청한 보충 재료({goal.Item})가 가방에 부족함"
                : "보충할 요리 재료가 가방에 부족함";
        return "";
    }

    internal static string ScriptMaterialShortWhy(World w, Entity p)
        => RequestedMaterialShortWhy(w, p, AILife.ForGoal(AIBrain.Goal));

    private static bool IsOffscreenPotEligible(World w, Entity p, PotMem m, string where, string mode, bool better, string item, string second)
    {
        if (m == null) return false;
        if (!(where == "" ? InBase(m) : PotKey(m) == where)) return false;
        bool namedAny = where != "" && mode == "";
        if (namedAny) return true;
        if (OtherPuttingAt(m.tile, m.id)) return false;
        if (mode == "put") return MemoryRank(w, p, m, mode, better, item, second) >= 0;
        bool avoidCleared = m.avoid == "" || (m.avoidUse != null && m.avoidUse.Putting);
        return avoidCleared && MemoryRank(w, p, m, mode, better, item, second) >= 0;
    }

    private static List<PotMem> EligibleOffscreenPots(World w, Entity p, float3 me, string where, string mode, string item, string second)
    {
        bool better = mode == "" && BestPair(w, p) != null;
        var mems = KnownPots().FindAll(m => !AIVision.CanSee(me, m.tile) && IsOffscreenPotEligible(w, p, m, where, mode, better, item, second));
        mems.Sort((a, b) =>
        {
            int ra = MemoryRank(w, p, a, mode, better, item, second), rb = MemoryRank(w, p, b, mode, better, item, second);
            return ra != rb ? ra.CompareTo(rb) : math.distance(me.xz, (float2)a.tile).CompareTo(math.distance(me.xz, (float2)b.tile));
        });
        return mems;
    }

    private static bool HasActionableVisiblePot(World w, Entity p, AIObservation o, LifeSelection goal, PotView pot, Pair best, bool hungry, out bool requiresWalk)
    {
        requiresWalk = false;
        string mode = goal.Mode ?? "";
        var bound = goal.Copy(); bound.Where = PotKey(pot);
        AICandidate cand = null;
        if (mode == "take")
        {
            cand = ExactCandidateCore(w, p, o, "", bound, checkWalk: false);
            if (cand == null && pot.Cooking) { var wait = bound.Copy(); wait.Mode = "wait"; wait.Item = ""; cand = ExactCandidateCore(w, p, o, "", wait, checkWalk: false); }
        }
        else if (mode == "wait") cand = ExactCandidateCore(w, p, o, "", bound, checkWalk: false);
        else if (mode == "put" || mode == "fill" || mode == "clear")
        {
            cand = InputRow(w, p, o, "", bound, pot, checkWalk: false);
            if (cand == null && mode == "put") cand = ClearoutRow(w, p, o, "", pot, goal, checkWalk: false);
        }
        else
        {
            var use = UseOf(pot);
            if (pot.outN > 0 && use.Kind != PotUseKind.Avoid && (OutputMine(pot) || hungry))
            {
                bound.Mode = "take"; bound.Item = IngredientKey(pot.outId, pot.outVar);
                cand = ExactCandidateCore(w, p, o, "", bound, checkWalk: false);
            }
            else if (pot.Cooking)
            {
                if (use.Kind == PotUseKind.Mine) { bound.Mode = "wait"; cand = ExactCandidateCore(w, p, o, "", bound, checkWalk: false); }
            }
            else if (best != null)
            {
                if (pot.Empty)
                {
                    bound.Mode = "put"; bound.Item = best.a.ToString(); bound.Second = best.b.ToString();
                    cand = ExactCandidateCore(w, p, o, "", bound, checkWalk: false);
                }
                if (cand == null) cand = ClearoutRow(w, p, o, "", pot, bound, checkWalk: false);
            }
        }
        if (cand == null) return false;
        requiresWalk = cand.kind == "cook" && !CanReachVisiblePotWalkOnly(w, p, pot.id, pot.tile);
        return true;
    }

    // Read-only cook approach probe sharing pot visibility, base scope, MemoryRank, and bag-pot placement checks.
    internal static DestApproachProbe EvaluateCookApproach(World w, Entity p, AIObservation o, AIGoal g, string stickyTargetKey, bool hasPlanWait,
        Func<string, bool> isExhausted, Func<bool> hasBagPotPlaceSpot)
    {
        var probe = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Cook) return probe;
        var goal = AILife.ForGoal(g);
        if (goal == null || AILife.RequestSatisfied(goal) || CountlessPutSatisfied(goal)) return probe;

        var obs = o;
        if (obs == null) return probe;
        string mode = goal.Mode ?? "", where = goal.Where ?? "";
        bool directNamed = !string.IsNullOrEmpty(where) && where.Contains("@");

        if (mode == "put" && !HasBagPutPair(w, p, goal.Item, goal.Second)) return probe;
        if (mode == "fill" && !HasBagFillIngredient(w, p, goal.Item)) return probe;

        var best = mode == "" ? BestPair(w, p) : null;
        bool better = best != null;
        bool hungry = mode == "" && NeedsFood(w, p, obs);

        var inView = KnownPotsInView(w, p, where);
        if (directNamed)
        {
            if (inView.Count > 0)
            {
                var livePot = inView[0];
                if (!HasActionableVisiblePot(w, p, obs, goal, livePot, best, hungry, out bool needWalk)) return probe;
                int steps = 0; string routeWhy = "";
                bool usable = !needWalk || AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = livePot.id, tile = livePot.tile }, out _, out steps, out routeWhy);
                probe.Eligible = true;
                probe.DirectNamed = true;
                probe.HasAlternative = false;
                probe.CanActNow = !needWalk;
                probe.RouteSteps = !needWalk ? 0 : usable ? steps : -1;
                probe.X = livePot.tile.x;
                probe.Y = livePot.tile.y;
                probe.Prefix = "요리 솥 접근";
                probe.TargetLabel = $"요리 솥 ({livePot.tile.x},{livePot.tile.y})";
                probe.TargetKey = PotKey(livePot);
                probe.StationId = ObjectID.CookingPot.ToString();
                probe.RouteWhy = usable ? "" : routeWhy;
                return probe;
            }
            var mem = KnownPots().Find(m => PotKey(m) == where);
            if (mem == null) return probe;
            if (AIVision.CanSee(obs.pos, mem.tile)) return probe;
            if (!IsOffscreenPotEligible(w, p, mem, where, mode, better, goal.Item, goal.Second)) return probe;
            bool memUsable = AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = mem.id, tile = mem.tile }, out _, out int memSteps, out string memRouteWhy);
            probe.Eligible = true;
            probe.DirectNamed = true;
            probe.HasAlternative = false;
            probe.CanActNow = false;
            probe.RouteSteps = memUsable ? memSteps : -1;
            probe.X = mem.tile.x;
            probe.Y = mem.tile.y;
            probe.Prefix = "요리 솥 접근";
            probe.TargetLabel = $"요리 솥 ({mem.tile.x},{mem.tile.y})";
            probe.TargetKey = PotKey(mem);
            probe.StationId = ObjectID.CookingPot.ToString();
            probe.RouteWhy = memUsable ? "" : memRouteWhy;
            return probe;
        }

        bool canActNow = false;
        bool hasAlt = hasPlanWait;
        PotMem stickyNoRoute = null; string stickyWhy = "";
        PotMem firstNoRoute = null; string firstWhy = "";
        PotMem firstRoutable = null; int firstRoutableSteps = -1;
        foreach (var pot in inView)
        {
            if (!HasActionableVisiblePot(w, p, obs, goal, pot, best, hungry, out bool needWalk)) continue;
            if (!needWalk) { canActNow = true; hasAlt = true; break; }
            string key = PotKey(pot);
            var pm = new PotMem { id = pot.id, tile = pot.tile };
            if (AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = pot.id, tile = pot.tile }, out _, out int visSteps, out string rejectWhy))
            {
                hasAlt = true;
                if (firstRoutable == null) { firstRoutable = pm; firstRoutableSteps = visSteps; }
                continue;
            }
            if (isExhausted != null && isExhausted(key)) continue;
            if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, key, StringComparison.Ordinal))
            {
                stickyNoRoute = pm; stickyWhy = rejectWhy;
            }
            if (firstNoRoute == null)
            {
                firstNoRoute = pm; firstWhy = rejectWhy;
            }
        }

        if (!hasAlt && where == "" && mode == "" && !KnowsAnyPot() && better)
        {
            AIBody.InventoryCounts(w, p).TryGetValue(ObjectID.CookingPot, out int hasPot);
            if (hasPot > 0 && hasBagPotPlaceSpot != null && hasBagPotPlaceSpot()) hasAlt = true;
        }

        var mems = KnownPots().FindAll(m => !AIVision.CanSee(obs.pos, m.tile)
            && IsOffscreenPotEligible(w, p, m, where, mode, better, goal.Item, goal.Second));
        float2 me = obs.pos.xz;
        mems.Sort((a, b) =>
        {
            int ra = MemoryRank(w, p, a, mode, better, goal.Item, goal.Second), rb = MemoryRank(w, p, b, mode, better, goal.Item, goal.Second);
            return ra != rb ? ra.CompareTo(rb) : math.distance(me, (float2)a.tile).CompareTo(math.distance(me, (float2)b.tile));
        });

        foreach (var m in mems)
        {
            string key = PotKey(m);
            if (AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = m.id, tile = m.tile }, out _, out int remSteps, out string rejectWhy))
            {
                hasAlt = true;
                if (firstRoutable == null) { firstRoutable = m; firstRoutableSteps = remSteps; }
                continue;
            }
            if (isExhausted != null && isExhausted(key)) continue;
            if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, key, StringComparison.Ordinal))
            {
                stickyNoRoute = m; stickyWhy = rejectWhy;
            }
            if (firstNoRoute == null)
            {
                firstNoRoute = m; firstWhy = rejectWhy;
            }
        }

        var chosen = stickyNoRoute ?? firstNoRoute ?? firstRoutable;
        if (chosen == null)
        {
            if (canActNow)
            {
                probe.Eligible = true;
                probe.DirectNamed = false;
                probe.HasAlternative = true;
                probe.CanActNow = true;
                probe.RouteSteps = 0;
                probe.Prefix = "요리 솥 접근";
                probe.StationId = ObjectID.CookingPot.ToString();
            }
            return probe;
        }
        bool noRouteChosen = stickyNoRoute != null || firstNoRoute != null;
        string chosenWhy = ReferenceEquals(chosen, stickyNoRoute) ? stickyWhy : firstWhy;
        probe.Eligible = true;
        probe.DirectNamed = false;
        probe.HasAlternative = hasAlt;
        probe.CanActNow = canActNow;
        probe.RouteSteps = noRouteChosen ? -1 : firstRoutableSteps;
        probe.X = chosen.tile.x;
        probe.Y = chosen.tile.y;
        probe.Prefix = "요리 솥 접근";
        probe.TargetLabel = $"요리 솥 ({chosen.tile.x},{chosen.tile.y})";
        probe.TargetKey = PotKey(chosen);
        probe.StationId = ObjectID.CookingPot.ToString();
        probe.RouteWhy = noRouteChosen ? chosenWhy : "";
        return probe;
    }

    // ------------------------------------------------------------------ 요리 스크립트 (2026-11-14, 2026-11-14-요리기다림판단.md 방안 2)
    // The rows the ① rules (Core/AICraftScript.cs, case Cook) need for a cook step that the ordinary build does not offer —
    // loaded by AIBrain.CraftScriptLoad while the rules are in charge.
    // A step with no where is bound to each known pot in view, nearest first (a take: the pots whose output is my dish first;
    // a put: empty pots first, then matching cooking pots, then clearouts), one row per pot by its state and pot judgement
    // (AIPotUse: a different-recipe cooking pot or active Putting pot gets no row):
    //   take             the output (ExactCandidate, the requested count), else a wait beside it while my dish cooks
    //   wait             the wait while my dish cooks
    //   put / fill / clear  the exact row; ingredients the step left open are chosen here (InputRow); a put blocked by another
    //                    dish in the output or a stalled input: the clearout of that pot first (ClearoutRow)
    //   no mode          nothing more (Candidates already gives one row per pot)
    // A step with a where: only that pot (so a take of a cooking pot gets its wait). Then every known pot of a shared base
    // remembered out of view, its walk (MemoryWalk) when eligible (MemoryRank; nothing known: always; different-recipe cooking
    // pot or active Putting pot: not walked to), in that order, then the nearest.
    public static List<AICandidate> ScriptRows(World w, Entity p, AIObservation o, string currentKey)
    {
        var res = new List<AICandidate>();
        S.lastWalkNoWay = false;
        S.lastWalkNoWayWhy = "";
        S.lastWalkNoWayKey = "";
        var goal = AILife.ForGoal(AIBrain.Goal);
        if (goal == null || AILife.RequestSatisfied(goal) || CountlessPutSatisfied(goal)) return res;
        string mode = goal.Mode ?? "", where = goal.Where ?? "";
        var inView = KnownPotsInView(w, p, where);
        if (mode == "take") inView = MineFirst(inView);
        if (mode == "put")
        {
            var emptyPuts = new List<AICandidate>();
            var coCookPuts = new List<AICandidate>();
            var clearouts = new List<AICandidate>();
            foreach (var pot in inView)
            {
                var bound = goal.Copy(); bound.Where = PotKey(pot);
                var c = InputRow(w, p, o, currentKey, bound, pot);
                if (c != null)
                {
                    if (pot.Empty) emptyPuts.Add(c);
                    else coCookPuts.Add(c);
                }
                else
                {
                    c = ClearoutRow(w, p, o, currentKey, pot, goal);
                    if (c != null) clearouts.Add(c);
                }
            }
            res.AddRange(emptyPuts);
            res.AddRange(coCookPuts);
            res.AddRange(clearouts);
        }
        else
        {
            foreach (var pot in inView)
            {
                var bound = goal.Copy(); bound.Where = PotKey(pot);
                AICandidate c = null;
                if (mode == "take")
                {
                    c = ExactCandidate(w, p, o, currentKey, bound);
                    if (c == null && pot.Cooking) { var wait = bound.Copy(); wait.Mode = "wait"; wait.Item = ""; c = ExactCandidate(w, p, o, currentKey, wait); }
                }
                else if (mode == "wait") c = ExactCandidate(w, p, o, currentKey, bound);
                else if (mode == "fill" || mode == "clear") c = InputRow(w, p, o, currentKey, bound, pot);
                if (c != null) res.Add(c);
            }
        }
        bool materialShort = (mode == "put" && !HasBagPutPair(w, p, goal.Item, goal.Second))
            || (mode == "fill" && !HasBagFillIngredient(w, p, goal.Item));
        if (!materialShort)
        {
            var mems = EligibleOffscreenPots(w, p, o.pos, where, mode, goal.Item ?? "", goal.Second ?? "");
            foreach (var m in mems)
            {
                var bound = goal.Copy(); bound.Where = PotKey(m);
                var walk = MemoryWalk(w, p, o, m, bound);
                if (walk != null) res.Add(walk);
            }
        }
        return res;
    }

    // Whether an offscreen remembered cooking pot holds the exact explicitly requested ingredient pair (direct or swapped)
    // and the bag can actually supply those remembered slot variations.
    internal static bool MemoryMatchesPut(World w, Entity p, PotMem m, string item, string second)
    {
        if (m == null || m.last == "" || !m.seen.Cooking) return false;
        if (string.IsNullOrEmpty(item) || string.IsNullOrEmpty(second)) return false;
        ObjectID inA = (ObjectID)m.seen.InA, inB = (ObjectID)m.seen.InB;
        bool direct = IngredientMatches(item, inA, m.seen.VarA) && IngredientMatches(second, inB, m.seen.VarB);
        bool swapped = IngredientMatches(item, inB, m.seen.VarB) && IngredientMatches(second, inA, m.seen.VarA);
        if (!direct && !swapped) return false;
        return HasBagPutPair(w, p, IngredientKey(inA, m.seen.VarA), IngredientKey(inB, m.seen.VarB));
    }

    // Whether a pot remembered out of view is worth the walk for the step's mode, and its order (lower first); -1:
    // not walked to. Its last look decides (nothing seen yet: always walked to, after the known useful ones).
    //   take             output, then cooking                 wait     cooking
    //   no mode          output, cooking, empty with a better pair in the bag
    //   put              empty (0), then cooking with matching pair (1)
    //   fill             one input only, then cooking (a top-up)          clear   something in
    internal static int MemoryRank(World w, Entity p, PotMem m, string mode, bool betterPair, string item, string second)
    {
        bool known = m.last != "", empty = !m.busy;
        int rank;
        switch (mode)
        {
            case "take": rank = m.outN > 0 ? 0 : m.cooking ? 1 : -1; break;
            case "wait": rank = m.cooking ? 0 : -1; break;
            case "": rank = m.outN > 0 ? 0 : m.cooking ? 1 : empty && betterPair ? 2 : -1; break;
            case "put": rank = empty ? 0 : MemoryMatchesPut(w, p, m, item, second) ? 1 : -1; break;
            case "fill": rank = !empty && !m.cooking ? 0 : m.cooking ? 1 : -1; break;
            case "clear": rank = !empty ? 0 : -1; break;
            default: rank = -1; break;
        }
        return known ? rank : 3;
    }

    // A put / fill / clear row of one pot. Ingredients the step names are used as named; one it left open (the protocol lets the
    // field choose a side of a put) is chosen among the bag's ingredients by the pair it makes: better than eating raw first,
    // then the most hunger over raw, the most hunger, the larger batch, the key order (BestPair's order, every valid pair kept).
    // A clear with no slot: input0, then input1.
    private static AICandidate InputRow(World w, Entity p, AIObservation o, string currentKey, LifeSelection s, PotView pot, bool checkWalk = true)
    {
        if (s.Mode == "clear")
        {
            if (!string.IsNullOrEmpty(s.Item)) return ExactCandidateCore(w, p, o, currentKey, s, checkWalk);
            foreach (var slot in new[] { "slot0", "slot1" }) { var q = s.Copy(); q.Item = slot; var c = ExactCandidateCore(w, p, o, currentKey, q, checkWalk); if (c != null) return c; }
            return null;
        }
        bool openA = string.IsNullOrEmpty(s.Item), openB = s.Mode == "put" && string.IsNullOrEmpty(s.Second);
        if (!openA && !openB) return ExactCandidateCore(w, p, o, currentKey, s, checkWalk);
        var keys = new List<string>();
        foreach (var x in Ingredients(w, p)) { string k = IngredientKey(x.item.objectID, x.item.variation); if (!keys.Contains(k)) keys.Add(k); }
        keys.Sort(StringComparer.Ordinal);
        AICandidate best = null; Pair bestPair = null;
        foreach (var a in openA ? keys : new List<string> { s.Item })
            foreach (var b in s.Mode != "put" ? new List<string> { s.Second ?? "" } : openB ? keys : new List<string> { s.Second })
            {
                var q = s.Copy(); q.Item = a; if (s.Mode == "put") q.Second = b;
                var c = ExactCandidateCore(w, p, o, currentKey, q, checkWalk: false);
                if (c?.cook == null) continue;
                var x = c.cook;
                var pair = x.Mode == "fill" ? (x.TargetSlot == 0 ? Predict(w, x.A, pot.inB) : Predict(w, pot.inA, x.A)) : Predict(w, x.A, x.B);
                if (pair == null) continue;
                pair.n = c.itemCount;
                if (best == null || PairBefore(pair, bestPair)) { best = c; bestPair = pair; }
            }
        if (best != null && checkWalk && best.kind == "cook" && !CanReachVisiblePotWalkOnly(w, p, pot.id, pot.tile))
            return VisiblePotWalk(w, p, pot, best.life ?? s);
        return best;
    }
    // Compares two cooking pairs using the shared strict weak ordering (ties keep the first in key order).
    internal static bool PairBefore(Pair a, Pair b)
    {
        return AIReportWorld.CookPairBefore(
            a.better, a.cookedHunger - a.rawA - a.rawB, a.buffCount, a.a != a.b, a.cookedHunger, a.n,
            b.better, b.cookedHunger - b.rawA - b.rawB, b.buffCount, b.a != b.b, b.cookedHunger, b.n);
    }

    // The facts the ① rules read for a cook step (AIBrain.CraftScriptPick): the output count of the step's pots in view it may take
    // from (a where: that pot), the shortest time left of my dish cooking (-1: none), the words of a blocked end — the pots as seen
    // (an avoided one with why: another member's dish cooking), or remembered, a full bag beside an output, the bag's ingredients —
    // and, for a take (its item) or a step with no mode, the words when what I put was taken out of its pot by someone else, saying who
    // ("" none), and whether another member took it into its bag (lostToBag: not in a chest).
    public static void ScriptFacts(World w, Entity p, out int outN, out float left, out string note, out string lost, out bool lostToBag)
        => ScriptFacts(w, p, out outN, out left, out note, out lost, out lostToBag, out _, targetKey: null);

    internal static void ScriptFacts(World w, Entity p, out int outN, out float left, out string note, out string lost, out bool lostToBag, out bool puttingWait)
        => ScriptFacts(w, p, out outN, out left, out note, out lost, out lostToBag, out puttingWait, targetKey: null);

    internal static void ScriptFacts(World w, Entity p, out int outN, out float left, out string note, out string lost, out bool lostToBag, string targetKey)
        => ScriptFacts(w, p, out outN, out left, out note, out lost, out lostToBag, out _, targetKey: targetKey);

    internal static void ScriptFacts(World w, Entity p, out int outN, out float left, out string note, out string lost, out bool lostToBag, out bool puttingWait, string targetKey)
    {
        outN = 0; left = -1f; puttingWait = false;
        var goal = AILife.ForGoal(AIBrain.Goal);
        string where = goal?.Where ?? "", mode = goal?.Mode ?? "";
        var parts = new List<string>();
        foreach (var pot in KnownPotsInView(w, p, where))
        {
            var use = UseOf(pot);
            if (AIPotUse.Allows(use, "take")) outN += pot.outN;
            if (use.Kind == PotUseKind.Mine && pot.Cooking && pot.timeLeft >= 0f && (left < 0f || pot.timeLeft < left)) left = pot.timeLeft;
            else if (use.Putting && use.HasMine && (pot.Cooking || (mode != "wait" && pot.outN > 0))) puttingWait = true;
            string room = "";
            if (pot.outN > 0 && AIInventory.Read(w, pot.entity, pot.outIdx, out var output) && MainRoom(w, p, output) <= 0) room = "(가방에 받을 자리 없음)";
            parts.Add("솥 " + pot.Text + room + (use.Kind == PotUseKind.Avoid ? " — 피함: " + use.Why : ""));
        }
        float3 mePos = AIBody.Pos(w, p);
        if (!puttingWait)
        {
            foreach (var m in KnownPots())
            {
                if (!(where == "" ? InBase(m) : PotKey(m) == where)) continue;
                if (AIVision.CanSee(mePos, m.tile)) continue;
                if (m.rec != null && !m.rec.Putting && OtherPuttingAt(m.tile, m.id)) { puttingWait = true; break; }
            }
        }
        if (parts.Count == 0)
        {
            var mems = KnownPots().FindAll(m => where == "" ? InBase(m) : PotKey(m) == where);
            parts.Add(mems.Count == 0 ? (where == "" ? "아는 솥 없음" : $"{where}는 기억한 솥이 아님") : "보이는 솥 없음; 기억: " + string.Join("; ", mems.ConvertAll(MemText)));
        }
        bool materialShort = !string.IsNullOrEmpty(RequestedMaterialShortWhy(w, p, goal));
        if (!materialShort)
        {
            float3 me = AIBody.Pos(w, p);
            var eligible = EligibleOffscreenPots(w, p, me, where, mode, goal?.Item ?? "", goal?.Second ?? "");
            if (!string.IsNullOrEmpty(targetKey))
            {
                var target = eligible.Find(m => PotKey(m) == targetKey);
                if (target != null)
                {
                    if (S.lastWalkNoWay && S.lastWalkNoWayKey == targetKey && !string.IsNullOrEmpty(S.lastWalkNoWayWhy))
                        parts.Add(S.lastWalkNoWayWhy);
                    else
                    {
                        if (!AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = target.id, tile = target.tile }, out _, out _, out string rejectWhy))
                            parts.Add($"솥 ({target.tile.x},{target.tile.y})로 갈 길 없음({rejectWhy})");
                    }
                }
            }
            else if (S.lastWalkNoWay && !string.IsNullOrEmpty(S.lastWalkNoWayWhy) && eligible.Exists(m => PotKey(m) == S.lastWalkNoWayKey))
            {
                parts.Add(S.lastWalkNoWayWhy);
            }
            else
            {
                foreach (var m in eligible)
                {
                    if (!AICraft.TryApproachPlan(w, p, new AIMemory.Station { id = m.id, tile = m.tile }, out _, out _, out string rejectWhy))
                    {
                        parts.Add($"솥 ({m.tile.x},{m.tile.y})로 갈 길 없음({rejectWhy})");
                        break;
                    }
                }
            }
        }
        note = string.Join("; ", parts) + ". 가방 재료 " + IngredientsText(w, p);
        lost = ""; lostToBag = false;
        if (mode == "take" || mode == "") LostNote(where, mode == "take" ? goal?.Item ?? "" : "", out lost, out lostToBag);
    }

    internal const string LostSelectedPot = "선택한 솥이 사라지거나 다른 멤버가 쓰기 시작함";
    private const string OutsideView = "선택한 솥이 현재 관측 밖";

    internal static string CheckSelectedPot(World w, Entity p, Entity selected, string outsideView, out PotView pot)
    {
        pot = null;
        if (!IsKnownPot(w, selected)) return LostSelectedPot;
        pot = PotsInView(w, p).Find(v => v.entity == selected);
        return pot == null ? outsideView : null;
    }

    public static string Stale(World w, Entity p, AICandidate c)
    {
        if (c.kind == "cookwait")
        {
            string problem = CheckSelectedPot(w, p, c.entity, OutsideView, out var pot);
            return problem ?? (!pot.Cooking ? "선택한 솥이 더는 요리 중이 아님" : !Allows(pot, "wait") ? LostSelectedPot : null);
        }
        return c.cook == null ? "정확한 요리 선택 payload 없음" : Stale(w, p, c.cook);
    }
    internal static string Stale(World w, Entity p, Selection x)
    {
        string gate = AIInventory.Gate(w, p); if (gate != null) return gate;
        string problem = CheckSelectedPot(w, p, x.Pot, OutsideView, out var selectedPot);
        return problem ?? StaleContents(w, p, x, selectedPot);
    }

    internal static string StaleContents(World w, Entity p, Selection x, PotView selectedPot)
    {
        if (PotKey(selectedPot) != x.Where) return "선택한 솥의 종류/위치가 바뀜";
        if (!AIInventory.Read(w, x.Pot, 0, out var a) || !a.EqualsExact(x.InputA) || !AIInventory.Read(w, x.Pot, 1, out var b) || !b.EqualsExact(x.InputB) || !AIInventory.Read(w, x.Pot, x.OutputSlot, out var output) || !output.EqualsExact(x.BeforeOutput)) return "선택 뒤 솥 입력/출력 슬롯이 바뀜";
        // another member started sending into it meanwhile (its record is read before this one sends)
        bool allowed = !x.Clearout && x.Mode == "put"
            ? AIPotUse.AllowsPut(UseOf(selectedPot), PotStateOf(selectedPot), (int)x.A, x.VarA, (int)x.B, x.VarB, out bool swapped) && !swapped
            : Allows(selectedPot, x.Clearout ? "clearout" : x.Mode);
        if (!allowed) return LostSelectedPot + ": " + UseOf(selectedPot).Why;
        if (x.Mode == "take") return MainRoom(w, p, output) < x.Amount ? "선택 뒤 가방 수령 공간이 줄어듦" : null;
        if (x.Mode == "clear") return MainRoom(w, p, x.TargetSlot == 0 ? a : b) < x.Amount ? "선택 뒤 가방 수령 공간이 줄어듦" : null;
        if (!AIInventory.Read(w, p, x.SlotA, out a) || !a.EqualsExact(x.SourceA)) return "선택한 첫 재료 슬롯/variation/수량이 바뀜";
        if (x.Mode == "put" && (!AIInventory.Read(w, p, x.SlotB, out b) || !b.EqualsExact(x.SourceB))) return "선택한 둘째 재료 슬롯/variation/수량이 바뀜";
        return null;
    }

    // Refreshes a cooking top-up put baseline right before send when normal cooking progressed during approach.
    internal static void TryRefreshCookingPutBaseline(World w, Selection x, PotView selectedPot)
    {
        if (x == null || selectedPot == null || x.Clearout || x.Mode != "put") return;
        if (x.InputA.objectID == ObjectID.None && x.InputB.objectID == ObjectID.None) return;
        if (PotKey(selectedPot) != x.Where) return;
        if (!AIInventory.Read(w, x.Pot, 0, out var curA) || !AIInventory.Read(w, x.Pot, 1, out var curB) || !AIInventory.Read(w, x.Pot, x.OutputSlot, out var curOut)) return;
        if (!AIPotUse.AllowsPut(UseOf(selectedPot), PotStateOf(selectedPot), (int)x.A, x.VarA, (int)x.B, x.VarB, out bool swapped) || swapped) return;
        if (selectedPot.outN > 0 && (selectedPot.outId != x.Output || selectedPot.outVar != x.OutputVariation)) return;
        if (9999 - selectedPot.outN < x.Amount) return;
        if (SlotRoom(w, x.Pot, 0, x.SourceA) < x.Amount || SlotRoom(w, x.Pot, 1, x.SourceB) < x.Amount) return;
        x.InputA = curA;
        x.InputB = curB;
        x.BeforeOutput = curOut;
    }
    public static AISkill Make(AICandidate c)
    {
        var s = new CookSkill(c.cook);
        if (!string.IsNullOrEmpty(c.key)) s.SetWorkKey(c.key, c.cook != null ? FailureWorkKeyFact.Named(c.key, c.cook.NormalizedKey ?? c.key) : FailureWorkKeyFact.Plain(c.key));
        return s;
    }
    // The ordinary cook rows. A step with no mode: one row per known pot in
    // view — my dish in the output → take it; another's finished dish → take it only when I need food (hunger below
    // AIFood.EatBelow or no food in the bag); my dish cooking → wait; an empty pot and a pair → put (another dish in the output or a
    // stalled input first: the clearout); no pot known in a shared base → place one from the bag.
    public static List<AICandidate> Candidates(World w, Entity p, AIObservation o, string currentKey)
    {
        var result = new List<AICandidate>();
        var selection = AILife.ForGoal(AIBrain.Goal);
        if (!string.IsNullOrEmpty(selection.Mode))
        {
            var exact = ExactCandidate(w, p, o, currentKey, selection);
            if (exact != null) result.Add(exact);
            return result;
        }
        var best = BestPair(w, p); // recommendation only; every valid pair remains reachable through the tree
        bool hungry = NeedsFood(w, p, o);
        foreach (var pot in MineFirst(KnownPotsInView(w, p, selection.Where)))
        {
            var use = UseOf(pot);
            var chosen = selection.Copy(); chosen.Where = PotKey(pot);
            AICandidate candidate = null;
            if (pot.outN > 0 && use.Kind != PotUseKind.Avoid && (OutputMine(pot) || hungry)) { chosen.Mode = "take"; chosen.Item = IngredientKey(pot.outId, pot.outVar); candidate = ExactCandidate(w, p, o, currentKey, chosen); }
            else if (pot.Cooking) { if (use.Kind != PotUseKind.Mine) continue; chosen.Mode = "wait"; candidate = ExactCandidate(w, p, o, currentKey, chosen); }
            else if (best != null)
            {
                if (pot.Empty) { chosen.Mode = "put"; chosen.Item = best.a.ToString(); chosen.Second = best.b.ToString(); candidate = ExactCandidate(w, p, o, currentKey, chosen); }
                if (candidate == null) candidate = ClearoutRow(w, p, o, currentKey, pot, chosen);
            }
            if (candidate != null) result.Add(candidate);
        }
        if (string.IsNullOrEmpty(selection.Where) && !KnowsAnyPot()) result.AddRange(PlaceCandidates(w, p, o));
        return result;
    }

    // ------------------------------------------------------------------ reports

    public static string PromptLine(World server, Entity player, AIObservation o)
    {
        if (AIBrain.Goal.kind != GoalKind.Cook) return "";
        var best = BestPair(server, player);
        var own = FirstKnownPotInView(server, player);
        return $"요리: 솥 {(own != null ? own.Text + AvoidText(own) : S.pots.Count > 0 ? $"{S.pots.Count}개(화면 밖)" : "없음")}. 가방 재료 {IngredientsText(server, player)}. 가장 나은 짝 {(best == null ? "없음" : best.Text + " — " + best.why)}. 규칙: {Rule}.";
    }

    // Whether a cook goal makes sense now (the upper LLM's answer check).
    public static string CanCook(World server, Entity player) =>
        CanCookNow(server, player) ? null : "가방에 유효한 요리 재료 짝이 없고 솥에 꺼낼 것·요리 중인 것도 없음(cook 참고)";

    // ------------------------------------------------------------------ /ai cook (test)

    public static void Command(World server, Entity player, string[] parts)
    {
        string a = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        if (a == "잊기" || a == "forget")
        {
            if (!AIBody.TestCommandsOn)
            {
                AIPlayerSpikeMod.Log("chat command '/ai cook 잊기' refused: test-only commands are off");
                AIPlayerSpikeMod.Reply("'/ai cook 잊기'은(는) 시험용 명령이라 꺼져 있습니다.");
                return;
            }
            int n = S.pots.Count; S.pots.Clear(); S.watch.Clear(); AIMemory.MarkDirty(); AIMemory.Save(true);
            AIPlayerSpikeMod.Log($"COOK: {n} pots forgotten (/ai cook forget, test)");
            AIPlayerSpikeMod.Reply($"{AIAgent.Cur.Name} 요리 솥 기억 {n}개를 지웠습니다.");
            return;
        }
        var lines = new List<string>();
        foreach (var v in PotsInView(server, player)) lines.Add($"솥 {v.Text} [{UseWord(v)}]");
        foreach (var m in S.pots.Values) if (!lines.Exists(l => l.Contains($"({m.tile.x},{m.tile.y})"))) lines.Add($"솥 ({m.tile.x},{m.tile.y}) 화면 밖: {(m.last == "" ? "상태 모름" : m.last)}{(m.avoid == "" ? "" : " — " + m.avoid)}");
        // every pair from the bag with the prediction (good or not), for checking the numbers in play
        var counts = AIBody.InventoryCounts(server, player);
        var ing = new List<ObjectID>();
        foreach (var kv in counts) if (kv.Value > 0 && IsIngredient(server, kv.Key)) ing.Add(kv.Key);
        var preds = new List<string>();
        for (int i = 0; i < ing.Count; i++)
            for (int j = i; j < ing.Count; j++)
            {
                var p = Predict(server, ing[i], ing[j]);
                if (p != null) preds.Add($"{p.a}+{p.b}→{p.dish}(var {p.variation}) 배고픔 {p.cookedHunger} vs 날로 {p.rawA}+{p.rawB}, 효과 [{EffectsText(p.cooked, true)}] {(p.better ? "나음" : "아님")}");
            }
        foreach (var f in AIFood.InBag(server, player)) if (IsCookedFood(server, f.id, f.variation)) preds.Add($"가방 요리 {f.id}(var {f.variation}) x{f.count} 배고픔 +{f.hunger}");
        string txt = $"{AIAgent.Cur.Name} 요리 · 솥 [{string.Join(" / ", lines)}] · 재료 {IngredientsText(server, player)} · {string.Join(" / ", preds)}";
        AIPlayerSpikeMod.Log("COOK: " + txt);
        AIPlayerSpikeMod.Reply(txt.Length > 900 ? txt.Substring(0, 900) + "…" : txt);
    }
}

// Normal UI moves only. Queue acceptance is not a receipt; both bag consumption and pot state must agree.
public class CookSkill : AISkill, ILifeResult
{
    private readonly AICook.Selection _selected;
    private AICook.Selection _request;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _sentA, _sentB, _sentTake, _sentClear, _bonusPending;
    private int _beforeA, _beforeB, _beforeReceived, _sentBCount, _removedA;
    private float _sentAt, _bonusAt;
    private Unity.NetCode.NetworkTick _takeTick, _bonusTick, _putTick;
    private string _takeResult;
    private int2 _tile;
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived { get; private set; }
    public int RequestedWork => _request?.Amount ?? 0;
    public string ResultStage { get; private set; } = "unconfirmed";
    // a take / clear that empties a pot the step needs: never the step's confirmed work (AIBrain.CraftScriptEnded)
    public bool IsClearout => _request?.Clearout ?? _selected?.Clearout ?? false;
    public bool OnPot(int2 tile) { var x = _request ?? _selected; return x != null && x.Tile.x == tile.x && x.Tile.y == tile.y; }
    public CookSkill(AICook.Selection selection)
    {
        _selected = selection; Name = selection?.Clearout == true ? "솥 비우기" : selection?.Mode == "take" ? "요리 꺼내기" : selection?.Mode == "clear" ? "솥 재료 빼기" : "요리 투입";
        string rawKey = selection?.Key ?? "cook:missing";
        SetWorkKey(rawKey, selection != null && !string.IsNullOrEmpty(selection.NormalizedKey) ? FailureWorkKeyFact.Named(rawKey, selection.NormalizedKey) : FailureWorkKeyFact.Plain(rawKey));
    }
    private bool Reject(string why) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(why)); Facts.Add(why); return false; }
    public override bool Start(World server, Entity player, float now)
    {
        _request = _selected;
        if (_request == null) return Reject("정확한 요리 선택 조건을 만들 수 없음");
        string stale = AICook.Stale(server, player, _request); if (stale != null) return Reject(stale);
        SetWorkKey(_request.Key, !string.IsNullOrEmpty(_request.NormalizedKey) ? FailureWorkKeyFact.Named(_request.Key, _request.NormalizedKey) : FailureWorkKeyFact.Plain(_request.Key));
        var em = server.EntityManager;
        var pos = em.GetComponentData<LocalTransform>(_request.Pot).Position; _tile = AIBody.TileOf(pos);
        _beforeA = AICook.MainCount(server, player, _request.A, _request.VarA);
        _beforeB = AICook.MainCount(server, player, _request.B, _request.VarB);
        _beforeReceived = AICook.MainCount(server, player, _request.Output, _request.OutputVariation);
        Facts.Add($"요청 시도량 {_request.Amount}, {_request.Mode}, 솥 {_request.Pot.Index}:{_request.Pot.Version}, 재료 {_request.A} v{_request.VarA} → {_request.B} v{_request.VarB}; 가방 확보는 별도 관측");
        if (math.distance(AIBody.Pos(server, player).xz, pos.xz) > AIBase.ChestReach)
            _walk.Start(server, player, _tile, AIBase.ChestReach - 0.4f, now);
        return true;
    }
    private bool SameSource(World w, Entity p, int slot, ContainedObjectsBuffer before, int need)
    {
        return AIInventory.Read(w, p, slot, out var now) && now.EqualsIgnoreAmount(before) && now.amount >= need;
    }
    private int OutputProduced(AICook.PotView pot)
    {
        int before = _request.BeforeOutput.objectID == _request.Output && _request.BeforeOutput.variation == _request.OutputVariation ? _request.BeforeOutput.amount : 0;
        return pot.outId == _request.Output && pot.outVar == _request.OutputVariation ? math.max(0, pot.outN - before) : 0;
    }
    // every end that is not a confirmed put: a put record still sending is settled (my ingredients left in the pot keep a plain
    // record; nothing went in: none)
    private BodyInput Fail(World w, string why, SkillEnd end = SkillEnd.None)
    {
        if (_request != null) AICook.SettlePutting(w, _request, _removedA > 0);
        return Finish(SkillStatus.Failed, why, end);
    }
    private BodyInput Fail(World w, FailureReasonFact why, SkillEnd end = SkillEnd.None)
    {
        if (_request != null) AICook.SettlePutting(w, _request, _removedA > 0);
        return Finish(SkillStatus.Failed, why, end);
    }
    private string RecordObserved(World w, Entity p, string stage, int work, int received, string note)
    {
        if (_request != null && stage == "inserted") AICook.NoteInserted(_request);
        if (_request != null && stage == "received") AICook.NoteReceived(w, _request, received, AICook.PotsInView(w, p).Find(v => v.entity == _request.Pot));
        ResultStage = stage; ConfirmedWork = work; ConfirmedReceived = received;
        string cursor = "";
        var em = w.EntityManager;
        if (em.HasComponent<CraftingCD>(p) && AIInventory.Read(w, p, em.GetComponentData<CraftingCD>(p).outputSlotIndex, out var item) && item.objectID != ObjectID.None) cursor = $"; 커서 잔류 {item.objectID} v{item.variation} {item.amount}(가방 확보 아님)";
        string result = $"요청/이번 시도 {_request.Amount} / 확인된 작업 {work} / main inventory 확보 {received} / 이번 미확인 {math.max(0, _request.Amount - (stage == "received" ? received : work))}: {note}{cursor}";
        Facts.Add(result);
        return result;
    }
    private BodyInput EndObserved(World w, Entity p, string stage, int work, int received, string note)
    {
        return Finish(SkillStatus.Done, RecordObserved(w, p, stage, work, received, note));
    }
    public override BodyInput Tick(World w, Entity p, float now)
    {
        if (_request == null) return Fail(w, "요리 선택 payload 없음");
        if (_bonusPending)
        {
            if (AICraft.UIActionSettled(w, p, _bonusTick) || now - _bonusAt > 1.5f)
                return Finish(SkillStatus.Done, _takeResult);
            return BodyInput.Idle;
        }
        var em = w.EntityManager;
        if (_walk.Active)
        {
            if (!AICook.IsKnownPot(w, _request.Pot)) return Fail(w, AICook.LostSelectedPot);
            var target = em.GetComponentData<LocalTransform>(_request.Pot).Position;
            var status = _walk.Step(w, p, now, out var walkIn, arriveNow: math.distance(AIBody.Pos(w, p).xz, target.xz) <= AIBase.ChestReach, holdSlot: -1);
            if (status == WalkStatus.Failed) return Fail(w, NoteWalk(_walk.Words("선택한 솥으로 가지 못함: ")), _walk.FailCode);
            if (status == WalkStatus.Arrived) _walk.Stop();
            else return walkIn;
        }
        string problem = AICook.CheckSelectedPot(w, p, _request.Pot, "선택한 솥이 현재 보이지 않음", out var pot);
        if (problem != null) return Fail(w, problem);
        var face = AIBody.DirTo(AIBody.Pos(w, p), pot.pos.xz);
        if (!_sentA && !_sentB && !_sentTake && !_sentClear)
        {
            AICook.TryRefreshCookingPutBaseline(w, _request, pot);
            string stale = AIInventory.Gate(w, p) ?? AICook.StaleContents(w, p, _request, pot);
            if (stale != null) return Fail(w, stale);
            if (_request.Mode == "clear")
            {
                int end = AIInventory.MainEnd(w, p);   // S2 (2026-11-10): the open main size, not the cursor index (maxSize also covers unopened bag slots)
                if (!AICraft.QueueInventoryChange(w, p, Create.MoveOrDropAmount(_request.Pot, _request.TargetSlot, p, -1, end, _request.Amount, AIBody.Pos(w, p)))) return Fail(w, "입력 재료 빼기 UI 요청을 넣지 못함");
                _sentClear = true; _sentAt = now;
            }
            else if (_request.Mode == "take")
            {
                int end = AIInventory.MainEnd(w, p);   // S2
                _beforeReceived = AICook.MainCount(w, p, _request.Output, _request.OutputVariation);
                if (!_request.Clearout && !_request.HasOtherOwner && AICook.HasOtherOutputOwner(pot)) _request.HasOtherOwner = true;
                if (!AICraft.QueueInventoryChange(w, p, Create.MoveOrDropAmount(_request.Pot, _request.OutputSlot, p, -1, end, _request.Amount, AIBody.Pos(w, p)), out _takeTick, out _)) return Fail(w, "수령 UI 요청을 넣지 못함");
                _sentTake = true; _sentAt = now;
            }
            else if (_request.Mode == "fill")
            {
                AICook.NotePutting(_request);
                if (!AICraft.QueueInventoryChange(w, p, Create.MoveOrDropAmount(p, _request.SlotA, _request.Pot, _request.TargetSlot, -1, _request.Amount, AIBody.Pos(w, p)), out _putTick, out _)) return Fail(w, FailureReasonFact.Fixed($"입력{_request.TargetSlot} UI 요청을 넣지 못함", "입력# UI 요청을 넣지 못함"));
                _sentB = true; _sentBCount = _request.Amount; _beforeB = _beforeA; _sentAt = now;
            }
            else
            {
                AICook.NotePutting(_request);
                if (!AICraft.QueueInventoryChange(w, p, Create.MoveOrDropAmount(p, _request.SlotA, _request.Pot, 0, -1, _request.Amount, AIBody.Pos(w, p)), out _putTick, out _)) return Fail(w, FailureReasonFact.Fixed("입력0 UI 요청을 넣지 못함", "입력# UI 요청을 넣지 못함"));
                _sentA = true; _sentAt = now;
            }
            return new BodyInput { face = face, slot = -1 };
        }
        if (_sentClear)
        {
            int received = AICook.MainCount(w, p, _request.Output, _request.OutputVariation) - _beforeReceived;
            var beforeSlot = _request.TargetSlot == 0 ? _request.InputA : _request.InputB;
            int left = _request.TargetSlot == 0 ? (pot.inA == _request.Output && pot.inVarA == _request.OutputVariation ? pot.nA : 0) : (pot.inB == _request.Output && pot.inVarB == _request.OutputVariation ? pot.nB : 0);
            int removed = beforeSlot.amount - left;
            int cleared = math.min(_request.Amount, math.min(received, removed));
            if (cleared > 0) return EndObserved(w, p, "received", cleared, cleared, $"솥 입력{_request.TargetSlot} 잔류 {left}; 실제 입력 감소 {removed}, 가방 증가 {received}");
            if (now - _sentAt > 2f) ObserveOnce("clear-pending", $"입력 재료 회수 미확인: 가방 증가 {received}, 입력{_request.TargetSlot} 감소 {removed}, 솥 {pot.Text}; 재요청하지 않음");
            return new BodyInput { face = face, slot = -1 };
        }
        if (_sentTake)
        {
            if (!AICraft.UIActionSettled(w, p, _takeTick))
            {
                if (now - _sentAt > 2f) ObserveOnce("take-pending", $"수령 UI 요청 처리 대기: 솥 {pot.Text}; 재요청하지 않음");
                return new BodyInput { face = face, slot = -1 };
            }
            int received = AICook.MainCount(w, p, _request.Output, _request.OutputVariation) - _beforeReceived;
            int remaining = pot.outId == _request.Output && pot.outVar == _request.OutputVariation ? pot.outN : pot.outN == 0 ? 0 : _request.BeforeOutput.amount;
            int removed = _request.BeforeOutput.amount - remaining;
            // S3 (2026-11-10 가방상자-결함수정): the game may move more than asked (or another source adds the same dish); the
            // receipt counts at most the requested amount (as AISmelt does) instead of never confirming
            if (received > 0)
            {
                int counted = math.min(received, _request.Amount);
                string note = $"솥 출력 잔류 {pot.outN}; 실제 출력 감소 {removed}, 가방 증가 {received}{(received > _request.Amount ? $"(요청 {_request.Amount}개보다 많음 — 요청량만 수령으로 셈)" : "")}";
                Unity.NetCode.NetworkTick bonusTick = Unity.NetCode.NetworkTick.Invalid;
                if (AICook.AwardCookingTake(w, p, _request.Output, _request.OutputVariation, counted, out bonusTick, out string bonusNote) && !string.IsNullOrEmpty(bonusNote))
                    note += "; " + bonusNote;
                string result = RecordObserved(w, p, "received", counted, counted, note);
                if (bonusTick.IsValid)
                {
                    _bonusPending = true; _bonusTick = bonusTick; _bonusAt = now; _takeResult = result;
                    return new BodyInput { face = face, slot = -1 };
                }
                return Finish(SkillStatus.Done, result);
            }
            bool cursorHeld = em.HasComponent<CraftingCD>(p) && AIInventory.Read(w, p, em.GetComponentData<CraftingCD>(p).outputSlotIndex, out var curItem) && curItem.objectID != ObjectID.None;
            if (!cursorHeld)
                return Fail(w, $"수령 요청 처리 후 가방 증가 없음(출력 감소 {removed}, 솥 {pot.Text})");
            if (now - _sentAt > 2f) ObserveOnce("take-pending", $"가방 수령 미확인: 증가 {received}, 출력 감소 {removed}, 솥 {pot.Text}; 재요청하지 않음");
            return new BodyInput { face = face, slot = -1 };
        }
        int produced = OutputProduced(pot);
        int beforePotA = _request.InputA.objectID == _request.A && _request.InputA.variation == _request.VarA ? _request.InputA.amount : 0;
        int beforePotB = _request.Mode == "put" && _request.InputB.objectID == _request.B && _request.InputB.variation == _request.VarB ? _request.InputB.amount : 0;
        if (_sentA && !_sentB)
        {
            int removed = _beforeA - AICook.MainCount(w, p, _request.A, _request.VarA);
            int presentA = pot.inA == _request.A && pot.inVarA == _request.VarA ? pot.nA : 0;
            int presentB = pot.inB == _request.B && pot.inVarB == _request.VarB ? pot.nB : 0;
            int cookedA = math.max(produced, math.max(0, beforePotB - presentB));
            int addedA = math.max(0, presentA - beforePotA + cookedA);
            _removedA = math.min(_request.Amount, math.min(removed, addedA));
            if (_removedA > 0)
            {
                bool slotBUnexpected = _request.InputB.objectID == ObjectID.None
                    ? (!pot.Empty && pot.nB > 0)
                    : (pot.nB > 0 && (pot.inB != _request.B || pot.inVarB != _request.VarB));
                if (slotBUnexpected) return Fail(w, FailureReasonFact.Fixed("첫 투입 뒤 입력1이 다른 요청으로 바뀜; 자동 대체하지 않음", "첫 투입 뒤 입력#이 다른 요청으로 바뀜; 자동 대체하지 않음"));
                if (!SameSource(w, p, _request.SlotB, _request.SourceB, _removedA)) return Fail(w, FailureReasonFact.Fixed("첫 투입 뒤 선택한 둘째 재료 슬롯이 바뀜; 현재 입력0은 솥에 잔류", "첫 투입 뒤 선택한 둘째 재료 슬롯이 바뀜; 현재 입력#은 솥에 잔류"));
                _beforeB = AICook.MainCount(w, p, _request.B, _request.VarB);
                if (!AICraft.QueueInventoryChange(w, p, Create.MoveOrDropAmount(p, _request.SlotB, _request.Pot, 1, -1, _removedA, AIBody.Pos(w, p)), out _putTick, out _)) return Fail(w, FailureReasonFact.Fixed("입력0 일부 투입 뒤 입력1 요청을 넣지 못함; 입력0 잔류", "입력# 일부 투입 뒤 입력# 요청을 넣지 못함; 입력# 잔류"));
                _sentB = true; _sentBCount = _removedA; _sentAt = now;
                return new BodyInput { face = face, slot = -1 };
            }
            if (_putTick.IsValid && AICraft.UIActionSettled(w, p, _putTick))
                return Fail(w, FailureReasonFact.Fixed($"입력0 투입 요청 처리 후 솥 반영 없음(가방 감소 {removed}, 입력0 {presentA})", "입력# 투입 요청 처리 후 솥 반영 없음"));
            if (now - _sentAt > 2f) ObserveOnce("first-pending", $"입력0 투입 미확인: 가방 감소 {removed}, 입력0 {presentA}; 입력1을 미리/반복 보내지 않음");
            return new BodyInput { face = face, slot = -1 };
        }
        if (_request.Mode == "fill")
        {
            int removedFill = _beforeB - AICook.MainCount(w, p, _request.A, _request.VarA);
            int present = _request.TargetSlot == 0 ? (pot.inA == _request.A && pot.inVarA == _request.VarA ? pot.nA : 0) : (pot.inB == _request.A && pot.inVarB == _request.VarA ? pot.nB : 0);
            var beforeSlot = _request.TargetSlot == 0 ? _request.InputA : _request.InputB;
            int beforePresent = beforeSlot.objectID == _request.A && beforeSlot.variation == _request.VarA ? beforeSlot.amount : 0;
            var otherBeforeSlot = _request.TargetSlot == 0 ? _request.InputB : _request.InputA;
            int otherBefore = otherBeforeSlot.objectID != ObjectID.None ? otherBeforeSlot.amount : 0;
            int otherPresent = _request.TargetSlot == 0
                ? (otherBeforeSlot.objectID != ObjectID.None && pot.inB == otherBeforeSlot.objectID && pot.inVarB == otherBeforeSlot.variation ? pot.nB : 0)
                : (otherBeforeSlot.objectID != ObjectID.None && pot.inA == otherBeforeSlot.objectID && pot.inVarA == otherBeforeSlot.variation ? pot.nA : 0);
            int cookedFill = math.max(produced, math.max(0, otherBefore - otherPresent));
            int added = math.max(0, math.min(_sentBCount, math.min(removedFill, present - beforePresent + cookedFill)));
            if (added > 0) return EndObserved(w, p, "inserted", added, 0, $"투입 단계, 음식 확보 아님. 입력{_request.TargetSlot}에 실제 {added} 추가; 실제 입력 [{pot.nA},{pot.nB}], 출력 {pot.outN}, 확인된 자동 생산 {cookedFill}");
            if (_putTick.IsValid && AICraft.UIActionSettled(w, p, _putTick))
                return Fail(w, FailureReasonFact.Fixed($"입력{_request.TargetSlot} 투입 요청 처리 후 솥 반영 없음(가방 감소 {removedFill}, 입력 {present})", "입력# 투입 요청 처리 후 솥 반영 없음"));
            if (now - _sentAt > 2f) ObserveOnce("fill-pending", $"입력{_request.TargetSlot} 투입 미확인: 가방 감소 {removedFill}, 입력 {present}(이전 {beforePresent}), 출력증가 {produced}; 반복 발송하지 않음");
            return new BodyInput { face = face, slot = -1 };
        }
        ObjectID bId = _request.B;
        int bVar = _request.VarB;
        int removedB = _beforeB - AICook.MainCount(w, p, bId, bVar);
        int presentA2 = pot.inA == _request.A && pot.inVarA == _request.VarA ? pot.nA : 0;
        int presentB2 = pot.inB == bId && pot.inVarB == bVar ? pot.nB : 0;
        int cooked = math.max(produced, math.max(0, (beforePotA + _removedA) - presentA2));
        int addedB = math.max(0, presentB2 - beforePotB + cooked);
        int addedA2 = math.max(0, presentA2 - beforePotA + cooked);
        int confirmedB = math.min(_sentBCount, math.min(removedB, addedB));
        int confirmedA = math.min(_removedA, addedA2);
        int confirmed = math.max(0, math.min(confirmedA, confirmedB));
        if (confirmed > 0) return EndObserved(w, p, "inserted", confirmed, 0, $"투입 단계, 음식 확보 아님. 실제 입력 [{pot.nA},{pot.nB}], 출력 {pot.outN}, 확인된 자동 생산 {cooked}; 남은 빈 입력은 다음 fill 선택");
        if (_putTick.IsValid && AICraft.UIActionSettled(w, p, _putTick))
            return Fail(w, FailureReasonFact.Fixed($"둘째 투입 요청 처리 후 솥 반영 없음(가방 감소 {removedB}, 입력1 {presentB2})", "둘째 투입 요청 처리 후 솥 반영 없음"));
        if (now - _sentAt > 2f) ObserveOnce("pair-pending", $"둘째 투입 미확인: 가방 감소 {removedB}, 입력1 {presentB2}, 출력증가 {produced}; 요청량 전체 성공으로 세지 않고 반복 발송하지 않음");
        return new BodyInput { face = face, slot = -1 };
    }
    public override string Progress(World server, Entity player) => _walk.Active ? "선택한 솥으로 이동" : $"요리 {_request?.Mode}{(_request != null && _request.TargetSlot >= 0 ? " 입력" + _request.TargetSlot : "")}: 이번 요청 {RequestedWork}, 확인 {ConfirmedWork}, 확보 {ConfirmedReceived}, {ResultStage}";
    public override void Cleanup(World server) { _walk.Stop(); if (_request != null) AICook.SettlePutting(server, _request, _removedA > 0); }
}
