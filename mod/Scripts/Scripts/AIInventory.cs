// Concrete inventory choices. The AI chooses a source, destination and operation; the game processes normal UI
// requests. Results are observed from both slots, never inferred from queue acceptance.
using System;
using System.Collections.Generic;
using System.Text;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AIInventory
{
    private sealed class Hand
    {
        public int slot;
        public ContainedObjectsBuffer item;
    }
    private sealed class State
    {
        public AIGoal goal;
        public bool done;
        public string result = "";
        public Hand mining, weapon;
        // 7-실기2분석 B5/R10: the weapon chosen in combat (a combat wield, or the hand weapon taken at a combat build) is kept apart
        // from `weapon` (a bag-menu hold, the rule before this branch); TryChosenHand reads it only while the combat mode is on
        public Hand combatWeapon; public bool combatOn;
        public InventoryDropProgress drop;
        public int movedOther;
        public int moved => goal?.kind == GoalKind.Drop ? drop.Confirmed : movedOther;
        public long goalSetMs; public bool shareShortOk;   // 공용생활 실기 1판 D2: when this goal was set (unix ms); the ① rules found nothing more for it (AllowShareShort)
        public Entity openChest;
        public readonly HashSet<string> areaRepWalks = new HashSet<string>();   // area representative walks of this character's current build (merge review L-6)
        // a give of this goal left its item on the floor (the receipt limit, AIGiveLimits)
        public AIGoal floorGoal; public string floorWords;
        public int floorPut, floorBagAfter = -1;   // 검수 G1-a: units put down, the bag count of the item right after (-1 unknown)
        public readonly FloorLeftLog floorLog = new FloorLeftLog();   // 검수 G5: the gives left on the floor, per plan source (a bag goal does not clear it)
    }
    private static readonly Dictionary<AIAgent, State> States = new Dictionary<AIAgent, State>();
    private static State S { get { var a = AIAgent.Cur; if (!States.TryGetValue(a, out var s)) States[a] = s = new State(); return s; } }
    public static void Reset() { States.Remove(AIAgent.Cur); InventorySkill.ClearSpotMemo(); }   // the give's failed spots go with the world

    public static bool OwnsGoal(AIGoal g) => g != null && (g.kind == GoalKind.Equip || g.kind == GoalKind.Unequip || g.kind == GoalKind.Hold || g.kind == GoalKind.Take || g.kind == GoalKind.Drop || g.kind == GoalKind.Give || g.kind == GoalKind.Use || g.kind == GoalKind.Store && (g.item != ObjectID.None || g.count > 0 || g.keep >= 0 || g.slot >= 0 || !string.IsNullOrEmpty(g.where)));
    public static void GoalSet(World world, Entity player, AIGoal g)
    {
        var s = S;
        s.goal = g; s.done = false; s.result = ""; s.movedOther = 0; s.goalSetMs = AIShare.NowUnixMs; s.shareShortOk = false;
        s.floorGoal = null; s.floorWords = null; s.floorPut = 0; s.floorBagAfter = -1;
        if (g?.kind != GoalKind.Drop) return;
        object owner = AIPlanner.PlanOwns(g.source) ? (object)AIPlanner.Cur.Plan.Current ?? g : g;
        if (s.drop == null || !s.drop.Owns(owner)) s.drop = new InventoryDropProgress(owner, g.count);
        s.done = s.drop.Complete;
        if (s.done || s.drop.Unconfirmed) s.result = s.drop.Summary();
    }
    internal static bool DropUnconfirmed(PlanStep step) => S.drop?.Owns(step) == true && S.drop.Unconfirmed;
    internal static InventoryDropProgress DropFor(AIGoal g)
        => g?.kind == GoalKind.Drop && ReferenceEquals(g, S.goal) && ReferenceEquals(g, AIGoals.Goal) ? S.drop : null;
    // 실행층 정비 ①: the give skill noted that this goal's give lies on the floor unreceived; the planner's
    // give step's ① rules end that give then instead of waiting for its time limit
    internal const string IdleFloorSource = "idle";   // 사용자 플레이 3 G: the idle work's give (no goal) in the floor records
    internal static void NoteFloor(AIGoal g, string words, int put = 0, int bagAfter = -1, string item = null, float now = -1f, bool stackable = false, int variation = 0, int amount = -1)
    {
        S.floorGoal = g; S.floorWords = words; S.floorPut = put; S.floorBagAfter = bagAfter;
        // 검수 G5: kept with the plan (source) whose give it was; 사용자 플레이 3 G: with the bag count right after and when, and the idle
        // work's give too (no goal: source "idle") — a later plan's give step does not put the same thing down again when it came back
        if (g == null || g.kind == GoalKind.Give) S.floorLog.Note(g?.source ?? IdleFloorSource, g != null ? g.item.ToString() : item, bagAfter, now, stackable, variation, amount);
    }
    internal static string FloorLeft(AIGoal g) => g != null && ReferenceEquals(S.floorGoal, g) ? S.floorWords : null;
    // 검수 G1-a: this goal's put down — units put down and the bag count right after it (-1 unknown)
    internal static bool FloorCounts(AIGoal g, out int put, out int bagAfter)
    {
        bool mine = g != null && ReferenceEquals(S.floorGoal, g);
        put = mine ? S.floorPut : 0; bagAfter = mine ? S.floorBagAfter : -1;
        return mine;
    }
    // the give / store / take of this goal was confirmed to the goal's count (S.done, set by Completed), still readable after its goal ended
    internal static bool Delivered(AIGoal g) => g != null && ReferenceEquals(S.goal, g) && S.done;
    // 공용생활 실기 1판 D2: the ① rules found the take step with nothing more to do (their blocked end asks the completion first) —
    // from now GoalDone may end it done-short when the shares cut it (AIBrain.CraftScriptApply only)
    internal static void AllowShareShort(AIGoal g) { if (g != null && ReferenceEquals(S.goal, g)) S.shareShortOk = true; }
    public static bool GoalDone(World world, Entity player, out string note)
    {
        note = S.result;
        if (!ReferenceEquals(S.goal, AIGoals.Goal)) return false;
        var g = S.goal;
        if (g != null && (g.kind == GoalKind.Store || g.kind == GoalKind.Take) && !AtBaseFor(world, player, g.where, g.kind == GoalKind.Store, true)) { note = "명시한 기지 기준점에 아직 도착하지 않음"; return false; }   // K5b N2: with basestock.on a take's base is its table chests (③-1); 보관base-통합: a store never waits for the core
        if (g.kind == GoalKind.Store && g.count <= 0 && StoreRemaining(world, player, g) == 0) { note = $"보관할 잔량 없음(실제 이동 {S.moved}, 남길 수량 {math.max(0, g.keep)})"; return true; }
        // 공용생활 실기 1판 D2 (review-2 3절): a chest take the ① rules found nothing more for (AllowShareShort, their blocked end) that
        // moved some and was cut by the shares in this goal is done-short — the rest is another's plan share — not blocked
        if (g.kind == GoalKind.Take && !S.done && S.shareShortOk && AIShare.TakeCutSince(g.item.ToString(), S.goalSetMs, out string cutWhere, out int cutOthers)
            && AIShareRules.TakeShortDone(S.moved, g.count, true)) { note = AIShareRules.TakeShortText(S.moved, g.count, g.item.ToString(), cutWhere, cutOthers); return true; }
        // 공용 용광로 순서 6-3 ② (#13): a pickup step whose chest has no more of my reservation ends done-short (some or none of it was there; the
        // rest is public now) — only a pickup kind step (none exists while smeltorder.off)
        if (g.kind == GoalKind.Take && !S.done && AIShare.PickupDoneShort(g.item.ToString(), g.where, g.count, S.moved, out string pickNote)) { note = pickNote; return true; }
        // 사용자 플레이 3 E: a hold / equip / unequip already met is done (the ① rules judge the completion before a blocked end, 실기 6 K4)
        if (!S.done && (g.kind == GoalKind.Hold || g.kind == GoalKind.Equip || g.kind == GoalKind.Unequip) && HandAlready(world, player, g.kind, g.item, g.where, g.slot) is string met) { note = met; return true; }
        return S.done;
    }
    // 사용자 플레이 3 E (2부 1042.6 hold CopperSword: the sword just made went into the empty hand slot; 2982.4 hold WoodBow: the fight
    // had put it in hand — both ended blocked "착용·들기 바로 줄 없음"): the step's state already holds (Core HandStepDone) — the
    // words, or null. 검수 반영 1: the step's slot, and the bag's same items with their
    // durability (a newer one in the bag means the step is to put that one on — 2262.3)
    internal static string HandAlready(World world, Entity player, GoalKind kind, ObjectID item, string where, int slot = -1)
    {
        if (kind == GoalKind.Unequip) return UnequipAlready(world, player, item, where, slot);
        if (item != ObjectID.None && (kind == GoalKind.Hold || kind == GoalKind.Equip))
        {
            HandItem Of(int i, ContainedObjectsBuffer x, string name = "", bool wanted = true) => new HandItem(i, x.objectID == ObjectID.None ? "" : x.objectID.ToString(), x.amount, AIGearState.MaxDurability(x), name, wanted);
            int held = HeldSlot(world, player);
            var hand = held >= 0 && Read(world, player, held, out var h) ? Of(held, h) : new HandItem(held, "", 0, 0);
            var worn = new List<HandItem>();
            if (kind == GoalKind.Equip) foreach (var s in GearSlots(world, player)) if (Read(world, player, s.slot, out var a) && a.objectID != ObjectID.None) worn.Add(Of(s.slot, a, s.name, WantsSlot(where, s.name)));
            var bag = new List<HandItem>();
            for (int i = MainStart(world, player); i < MainEnd(world, player); i++) if (Read(world, player, i, out var b) && b.objectID == item) bag.Add(Of(i, b));
            return HandStepDone.Met(kind == GoalKind.Hold, item.ToString(), where, slot, hand, worn, bag);
        }
        return null;
    }
    // 보관base-통합: a base-words store speaks of the main base's range (no stand at the core asked); a take as before
    public static string StallNote(World world, Entity player)
    {
        var g = AIGoals.Goal;
        if (Gate(world, player) is string gate) return gate;
        if (!IsBaseWhere(g?.where)) return "요청과 일치하는 현재 가방 물품·유효 목적 슬롯이 없음";
        if (g.kind == GoalKind.Store) return "본 기지 범위 안에 지금 넣을 수 있는 상자/슬롯이 없음";
        return AtBaseFor(world, player, g.where, false) ? "기지 기준점 도착 후 현재 관측·조작 가능한 상자/슬롯이 없음" : "명시한 기지 기준점으로 먼저 이동해야 함";
    }

    internal static bool Read(World world, Entity entity, int slot, out ContainedObjectsBuffer value)
    {
        value = default;
        if (world == null || !world.IsCreated) return false;
        var em = world.EntityManager;
        if (!em.Exists(entity) || !em.HasBuffer<ContainedObjectsBuffer>(entity)) return false;
        var b = em.GetBuffer<ContainedObjectsBuffer>(entity, true);
        if (slot < 0 || slot >= b.Length) return false;
        value = b[slot]; return true;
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
    internal static ObjectInfo Info(ContainedObjectsBuffer item) => item.objectID == ObjectID.None ? null : PugDatabase.GetObjectInfo(item.objectID, item.variation);
    internal static int Quantity(ContainedObjectsBuffer item) { if (item.objectID == ObjectID.None) return 0; var info = Info(item); return info != null && !info.isStackable ? 1 : item.amount; }
    internal static bool Identity(ContainedObjectsBuffer a, ContainedObjectsBuffer b) => a.objectID == b.objectID && a.variation == b.variation && a.auxDataIndex == b.auxDataIndex;
    internal static InventoryStamp Stamp(ContainedObjectsBuffer item) => new InventoryStamp((int)item.objectID, item.variation, item.auxDataIndex, item.amount, item.variationUpdateCount, Info(item)?.isStackable == true);
    // 2026-11-08 장비 상태: a durability item says its wear in words (AIGearState.SlotState), never a bare "상태 0"; an item
    // whose amount is only its count shows no state
    internal static string Text(ContainedObjectsBuffer x) { if (x.objectID == ObjectID.None) return "빈칸"; string st = AIGearState.SlotState(x); return $"{x.objectID}(변형 {x.variation}, {(st == null ? "" : st + ", ")}개수 {Quantity(x)})"; }
    internal static string TextShape(ContainedObjectsBuffer x) { if (x.objectID == ObjectID.None) return "빈칸"; string st = AIGearState.SlotStateShape(x); return $"{x.objectID}(변형 #, {(st == null ? "" : st + ", ")}개수 #)"; }

    internal static string Gate(World world, Entity player)
    {
        if (world == null || !world.IsCreated) return "게임 월드 없음";
        var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player) || !em.HasBuffer<InventoryBuffer>(player)) return "가방을 관측할 수 없음";
        if (!em.HasBuffer<UIActionBuffer>(player)) return "UIActionBuffer 없음";
        if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0) return "쓰러진 상태";
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<WorldInfoCD>()))
            if (q.CalculateEntityCount() == 1 && q.GetSingleton<WorldInfoCD>().guestMode && em.HasComponent<PlayerGhost>(player) && em.GetComponentData<PlayerGhost>(player).adminPrivileges <= 0) return "게스트 권한으로 가방 변경 불가";
        if (em.HasComponent<CraftingCD>(player))
        {
            int c = em.GetComponentData<CraftingCD>(player).outputSlotIndex;
            if (Read(world, player, c, out var cursor) && cursor.objectID != ObjectID.None) return "커서에 물품이 있음";
        }
        return null;
    }

    private static EquipmentCD Equipment(World world, Entity player)
    {
        var em = world.EntityManager;
        if (em.HasBuffer<EquipmentPresetsBuffer>(player) && em.HasComponent<ActiveEquipmentPresetCD>(player))
        {
            var p = em.GetBuffer<EquipmentPresetsBuffer>(player, true); int n = em.GetComponentData<ActiveEquipmentPresetCD>(player).Value;
            if (n >= 0 && n < p.Length) return p[n].equipment;
        }
        return em.GetComponentData<EquipmentCD>(player);
    }
    internal static List<(string name, int slot, ObjectType type)> GearSlots(World world, Entity player)
    {
        var l = new List<(string, int, ObjectType)>(); var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<EquipmentCD>(player)) return l;
        var e = Equipment(world, player);
        l.Add(("head", e.helmSlotIndex, ObjectType.Helm)); l.Add(("chest", e.breastSlotIndex, ObjectType.BreastArmor));
        l.Add(("legs", e.pantsSlotIndex, ObjectType.PantsArmor)); l.Add(("necklace", e.necklaceSlotIndex, ObjectType.Necklace));
        l.Add(("ring1", e.ring1SlotIndex, ObjectType.Ring)); l.Add(("ring2", e.ring2SlotIndex, ObjectType.Ring));
        l.Add(("offhand", e.offHandIndex, ObjectType.Offhand)); l.Add(("bag", e.bagIndex, ObjectType.Bag)); l.Add(("lantern", e.lanternIndex, ObjectType.Lantern));
        for (int i = 0; i < 4; i++) l.Add(("pouch" + (i + 1), e.GetPouchSlotIndex(i), ObjectType.Pouch));
        // 2026-11-08 빈 선택지 B5·B6: the pet slot (PetOwnerCD.SlotIndex) and the three vanity slots (VanitySlotsCD) are
        // player slots like the gear above. Vanity is never an implicit equip target (WantsSlot), only when named.
        if (em.HasComponent<PetOwnerCD>(player)) l.Add(("pet", em.GetComponentData<PetOwnerCD>(player).SlotIndex, ObjectType.Pet));
        if (em.HasComponent<VanitySlotsCD>(player))
        {
            var v = em.GetComponentData<VanitySlotsCD>(player);
            l.Add(("vanity_head", v.helmVanitySlotIndex, ObjectType.Helm)); l.Add(("vanity_chest", v.breastVanitySlotIndex, ObjectType.BreastArmor)); l.Add(("vanity_legs", v.pantsVanitySlotIndex, ObjectType.PantsArmor));
        }
        return l;
    }
    internal static bool IsGear(World world, Entity player, int slot) => GearSlots(world, player).Exists(x => x.slot == slot);
    // 2026-11-08 빈 선택지 B1: each worn pouch owns a separate inventory (InventoryBuffer whose extraInventorySizeSlot is
    // the pouch gear slot, InventoryConverter). Its size follows the pouch item (extraSize); an empty pouch slot gives 0.
    internal static List<(int pouch, int start, int end, int provider)> Pouches(World world, Entity player)
    {
        var l = new List<(int, int, int, int)>(); var em = world.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<EquipmentCD>(player) || !em.HasBuffer<InventoryBuffer>(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return l;
        var e = Equipment(world, player); var inventories = em.GetBuffer<InventoryBuffer>(player, true); int length = em.GetBuffer<ContainedObjectsBuffer>(player, true).Length;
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
    internal static bool IsCarried(World world, Entity player, int slot) => IsMain(world, player, slot) || IsPouch(world, player, slot);
    internal static List<int> CarriedSlots(World world, Entity player)
    {
        var l = new List<int>();
        int start = MainStart(world, player), end = MainEnd(world, player);
        for (int i = start; i < end; i++) l.Add(i);
        foreach (var pouch in Pouches(world, player)) for (int i = pouch.start; i < pouch.end; i++) l.Add(i);
        return l;
    }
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
            var e = Equipment(world, player);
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
    // End index of the inventory that holds `slot` in `entity` (MoveAmount's endIndex); main uses MainEnd as before.
    internal static int InventoryEnd(World world, Entity entity, int slot)
    {
        var em = world.EntityManager; if (!em.HasBuffer<InventoryBuffer>(entity)) return -1;
        var inventories = em.GetBuffer<InventoryBuffer>(entity, true);
        for (int j = 0; j < inventories.Length; j++)
            if (slot >= inventories[j].startIndex && slot < inventories[j].startIndex + inventories[j].size)
                return j == 0 && em.HasComponent<EquipmentCD>(entity) ? MainEnd(world, entity) : inventories[j].startIndex + inventories[j].size;
        return OwnSingleSlot(world, entity, slot) ? slot + 1 : -1;   // D1/D5: a gear or upgrade slot is a one-slot range of its own
    }
    internal static string SlotName(World world, Entity player, int slot)
    {
        if (IsMain(world, player, slot)) return slot < 10 ? "핫바 " + slot : "가방 " + slot;
        foreach (var pouch in Pouches(world, player)) if (slot >= pouch.start && slot < pouch.end) return $"파우치{pouch.pouch + 1} 칸 {slot}";
        foreach (var gear in GearSlots(world, player)) if (gear.slot == slot) return "착용 " + gear.name;
        return "슬롯 " + slot;
    }
    internal static string SlotNameShape(World world, Entity player, int slot) { if (IsMain(world, player, slot)) return slot < 10 ? "핫바 #" : "가방 #"; foreach (var pouch in Pouches(world, player)) if (slot >= pouch.start && slot < pouch.end) return "파우치# 칸 #"; foreach (var gear in GearSlots(world, player)) if (gear.slot == slot) return "착용 " + (gear.name == "ring1" || gear.name == "ring2" ? "ring#" : gear.name); return "슬롯 #"; }
    private static string Canonical(string s)
    {
        switch ((s ?? "").Trim().ToLowerInvariant())
        {
            case "helm": case "머리": return "head";
            case "breast": case "상의": case "흉갑": return "chest";
            case "pants": case "하의": return "legs";
            case "목걸이": return "necklace";
            case "반지1": return "ring1"; case "반지2": return "ring2";
            case "보조손": return "offhand"; case "가방": return "bag"; case "랜턴": return "lantern";
            case "펫": case "반려동물": return "pet";
            case "꾸미기 머리": case "vanity_helm": return "vanity_head"; case "꾸미기 상의": case "vanity_breast": return "vanity_chest"; case "꾸미기 하의": case "vanity_pants": return "vanity_legs";
            default: return (s ?? "").Trim().ToLowerInvariant();
        }
    }
    internal static bool WantsSlot(string where, string actual) => (string.IsNullOrEmpty(where) || where == "null") ? !actual.StartsWith("vanity") : Canonical(where) == actual;
    private static AIInventoryMove SwapMove(World world, Entity player, string mode, int source, int destination, string dest, AIGoal goal)
    {
        if (source == destination || !Read(world, player, source, out var a) || !Read(world, player, destination, out var b)) return null;
        return new AIInventoryMove { mode = mode, key = $"inventory:{mode}:{source}:{destination}", normalizedKey = $"inventory:{mode}:#:#", label = $"{mode} {Text(a)} 슬롯 {source} → {dest}({destination}), 이전 {Text(b)} → 슬롯 {source}", fromEntity = player, toEntity = player, from = source, to = destination, beforeFrom = a, beforeTo = b, goal = goal, destination = dest };
    }
    // 검수 2 N-F3 (2026-11-10): the hotbar slot a hold from a chest takes — the leaf says it before the walk, the errand uses
    // it at the chest: a hold goal's named hotbar slot, else an empty one, else the last that is not the held item, gear or a
    // tool (V6 6; the item there goes into the chest slot). -1: none (only the held item, gear and tools).
    // 가방상자 실기3 결함 8 / 검수 2 작은 것 7: what may be held — a hand tool or a tool (AIHandCapabilities.Holdable), or the item
    // a hold goal names (the hold moves, MenuMoves)
    internal static bool HoldKind(ObjectID item, string objectType)
    {
        var g = AIGoals.Goal;
        return AIHandCapabilities.Holdable(objectType, item.ToString()) || OwnsGoal(g) && g.kind == GoalKind.Hold && g.item == item;
    }
    // the hotbar slot a hold goal names for this item ("hotbar:N"; a slot-bound goal names none) — the goal's way, gear or not
    internal static bool NamedHoldSlot(ObjectID item, int hotbar)
    {
        var g = AIGoals.Goal;
        return OwnsGoal(g) && g.kind == GoalKind.Hold && g.slot < 0 && (g.item == ObjectID.None || g.item == item) && Canonical(g.where) == "hotbar:" + hotbar;
    }
    internal static int ChestHoldSlot(World world, Entity player, ObjectID item, System.Predicate<int> allowed = null)
    {
        var hot = HotbarTargets(world, player);
        foreach (int n in hot) if (NamedHoldSlot(item, n) && (allowed == null || allowed(n))) return n;
        foreach (int h in hot) if ((allowed == null || allowed(h)) && Read(world, player, h, out var x) && x.objectID == ObjectID.None) return h;
        int held = HeldSlot(world, player);
        for (int k = hot.Count - 1; k >= 0; k--)
        {
            int h = hot[k];
            if (h == held || allowed != null && !allowed(h) || !Read(world, player, h, out var x)) continue;
            var info = Info(x);
            if (info == null || !AIHandCapabilities.IsHandTool(info.objectType.ToString(), x.objectID.ToString()) && !AIHandCapabilities.IsGearKind(info.objectType.ToString())) return h;
        }
        return -1;
    }
    // The combat hand takes precedence only during combat.
    private static Hand WeaponHand() => S.combatOn ? (S.combatWeapon ?? S.weapon) : S.weapon;
    internal static int HeldSlot(World world, Entity player) { var em = world.EntityManager; return em.Exists(player) && em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).equippedSlotIndex : -1; }
    // the brain says when the combat mode is on (AIBrain.CombatModeObserve)
    internal static void SetCombat(bool on) { S.combatOn = on; }
    // TEST ONLY: select a working hotbar weapon and clear the combat override.
    internal static bool TestOnlyChooseWeapon(World world, Entity player, int slot, out string was, out bool empty, out bool weapon, out bool broken)
    {
        var old = WeaponHand(); was = old == null ? "none" : old.item.objectID.ToString();
        empty = !Read(world, player, slot, out var item) || item.objectID == ObjectID.None;
        var info = empty ? null : Info(item);
        weapon = info != null && AIHandCapabilities.IsWeapon(info.objectType.ToString());
        broken = !empty && PlayerController.ItemIsBroken(item.objectData);
        if (empty || !weapon || broken) return false;
        S.weapon = new Hand { slot = slot, item = item }; S.combatWeapon = null;
        return true;
    }
    private static AICandidate Candidate(AIInventoryMove m, bool progress) => new AICandidate { kind = "inventory", actionMode = m.mode, key = m.key, inventory = m, itemId = m.beforeFrom.objectID, itemVariation = m.beforeFrom.variation, itemCount = m.count, progress = progress };
    public static List<AICandidate> Candidates(World world, Entity player, AIObservation observation, string currentKey)
    {
        var result = new List<AICandidate>(); if (Gate(world, player) != null) return result;
        var g = AIGoals.Goal; bool own = OwnsGoal(g); var gear = GearSlots(world, player);
        if (own && ReferenceEquals(S.goal, g) && S.done) return result;
        int start = MainStart(world, player), end = MainEnd(world, player);
        if (!own || g.kind == GoalKind.Equip || g.kind == GoalKind.Hold)
        {
            for (int i = start; i < end; i++)
            {
                if (!Read(world, player, i, out var a) || a.objectID == ObjectID.None) continue;
                if (own && ((g.item != ObjectID.None && g.item != a.objectID) || (g.slot >= 0 && g.slot != i))) continue;
                var info = Info(a); if (info == null) continue;
                if ((!own || g.kind == GoalKind.Equip)) foreach (var target in gear)
                {
                    if (target.type != info.objectType || (own && !WantsSlot(g.where, target.name))) continue;
                    var m = SwapMove(world, player, "equip", i, target.slot, target.name, own ? g : null);
                    if (m == null || m.key == currentKey || Stale(world, player, m) != null) continue;
                    result.Add(Candidate(m, own));
                }
                if (!own || g.kind == GoalKind.Hold)
                {
                    // The destination is part of the offered choice. Empty slots first; occupied hotbar slots remain
                    // explicit swap choices so a full hotbar never silently discards or auto-selects an item.
                    var targets = new List<int>();
                    if (own && !string.IsNullOrEmpty(g.where) && g.where.StartsWith("hotbar:") && int.TryParse(g.where.Substring(7), out int explicitHotbar) && explicitHotbar >= 0 && explicitHotbar < math.min(10, end)) targets.Add(explicitHotbar);
                    else if (i < 10) targets.Add(i);
                    else
                    {
                        for (int h = start; h < math.min(10, end); h++) if (Read(world, player, h, out var v) && v.objectID == ObjectID.None) targets.Add(h);
                        if (targets.Count == 0) for (int h = start; h < math.min(10, end); h++) targets.Add(h);
                    }
                    foreach (int h in targets)
                    {
                        string destination = "hotbar:" + h;
                        if (own && !WantsSlot(g.where, destination) && g.where != "hand") continue;
                        AIInventoryMove m;
                        if (!own && i == HeldSlot(world, player)) continue;   // 가방상자 실기결함 7: the item already in the hand
                        if (i == h) m = new AIInventoryMove { mode = "hold", key = $"inventory:hold:{i}:{h}", normalizedKey = "inventory:hold:#:#", label = $"손에 들기 {Text(a)} 핫바 {h}", fromEntity = player, toEntity = player, from = i, to = h, beforeFrom = a, beforeTo = a, goal = own ? g : null, destination = destination };
                        else m = SwapMove(world, player, "hold", i, h, destination, own ? g : null);
                        if (m == null || m.key == currentKey || Stale(world, player, m) != null || (!own && IsChosen(world, player, m))) continue;
                        result.Add(Candidate(m, own));
                    }
                }
            }
        }
        if (!own || g.kind == GoalKind.Unequip)
        {
            foreach (var target in gear)
            {
                if (own && (!WantsSlot(g.where, target.name) || g.slot >= 0 && g.slot != target.slot) || !Read(world, player, target.slot, out var a) || a.objectID == ObjectID.None || own && g.item != ObjectID.None && a.objectID != g.item) continue;
                for (int i = start; i < end; i++)
                {
                    if (!Read(world, player, i, out var b) || b.objectID != ObjectID.None) continue;
                    var m = SwapMove(world, player, "unequip", target.slot, i, "bag:" + i, own ? g : null);
                    if (m != null && m.key != currentKey && Stale(world, player, m) == null) result.Add(Candidate(m, own));
                }
            }
        }
        if (own && (g.kind == GoalKind.Store || g.kind == GoalKind.Take))
        {
            if (g.slot >= 0 && !string.IsNullOrEmpty(g.where) && g.where != "base")
            {
                var selected = AILife.ForGoal(g); selected.RequestedCount = g.count > 0 ? math.max(0, g.count - MovedForGoal(g)) : 0;
                // Review-4 F1: an area where (area: / base:area:) names the chest by the open chest inside that area.
                // (상자 트리 재설계: an errand closes its chest when done, so a chest is open only while its errand runs)
                if (!(selected.Where ?? "").StartsWith("chest:", StringComparison.Ordinal) && S.openChest != Entity.Null)
                {
                    var openView = AIBase.ChestsInView(world, player).Find(c => c.entity == S.openChest);
                    var openMemory = openView == null ? null : AIBase.KnownChests().Find(c => math.all(c.tile == AIBody.TileOf(openView.pos)) && c.id == openView.id);
                    if (openMemory != null && ChestWhere(world, player, g.where, openMemory, TakeItem(g), g.kind == GoalKind.Store)) selected.Where = $"chest:{openMemory.tile.x},{openMemory.tile.y}";
                }
                var exact = ExactCandidate(world, player, observation, currentKey, selected);
                if (exact != null) result.Add(exact);
                else foreach (var candidate in CandidatesFor(world, player, observation, currentKey, g, g)) if (candidate.inventory?.mode == "inspect" || candidate.kind == "dig") result.Add(candidate);
            }
            else result.AddRange(CandidatesFor(world, player, observation, currentKey, g, g));
        }
        if (own && (g.kind == GoalKind.Drop || g.kind == GoalKind.Give)) result.AddRange(DropCandidates(world, player, observation, currentKey, g));
        return result;
    }
    // A query is not a goal assignment. Only a real current progressGoal may consume its receipts.
    public static List<AICandidate> CandidatesFor(World world, Entity player, AIObservation observation, string currentKey, AIGoal requestGoal, AIGoal progressGoal)
    {
        using (AIChestPair.Pick(world, player)) return CandidatesForNow(world, player, observation, currentKey, requestGoal, progressGoal);
    }
    private static List<AICandidate> CandidatesForNow(World world, Entity player, AIObservation observation, string currentKey, AIGoal requestGoal, AIGoal progressGoal)
    {
        if (requestGoal == null || (requestGoal.kind != GoalKind.Store && requestGoal.kind != GoalKind.Take) || Gate(world, player) != null) return new List<AICandidate>();
        AIGoal bound = ReferenceEquals(progressGoal, AIGoals.Goal) && ReferenceEquals(progressGoal, S.goal) ? progressGoal : null;
        var result = ChestCandidates(world, player, observation, currentKey, requestGoal, bound);
        if (bound != null)
            foreach (var candidate in result)
            {
                var binding = AILife.ForGoal(bound);
                binding.Mode = requestGoal.kind == GoalKind.Store ? "store" : "take"; binding.Where = requestGoal.where; binding.Slot = candidate.inventory == null ? -1 : GoalSourceSlot(world, candidate.inventory);
                if (candidate.inventory != null && candidate.inventory.beforeFrom.objectID != ObjectID.None) binding.Item = candidate.inventory.beforeFrom.objectID + "#v" + candidate.inventory.beforeFrom.variation;
                binding.RequestedCount = requestGoal.count > 0 ? math.max(0, requestGoal.count - (ReferenceEquals(requestGoal, bound) ? MovedForGoal(bound) : 0)) : 0; binding.OfferedCount = candidate.itemCount;
                candidate.life = binding;
            }
        return result;
    }
    public static int MovedForGoal(AIGoal goal) => ReferenceEquals(goal, AIGoals.Goal) && ReferenceEquals(goal, S.goal) ? S.moved : 0;
    // 상자분류정리 K5 (재검수 B'1): what the bag goal set last moved, read right after it ended (its route step expanded again for the rest)
    internal static int MovedOfLastGoal() => S.moved;
    private static AIGoal LifeQuery(LifeSelection selection)
    {
        AICraft.ParseItem(selection.Item, out ObjectID item);
        return new AIGoal { kind = selection.Mode == "store" ? GoalKind.Store : GoalKind.Take, item = item, itemName = item == ObjectID.None ? "" : item.ToString(), where = selection.Where ?? "", slot = selection.Slot, count = selection.RequestedCount,
            keep = selection.MatchesGoal && selection.Goal is AIGoal original ? original.keep : -1 };
    }
    // 상자 트리 재설계: the life storage leaves of one remembered chest as errands. A take lists the remembered kinds (an
    // unopened chest only the look), a store the carried slots; the amount is the request's remainder (else all).
    internal static List<AICandidate> LifeErrands(World world, Entity player, AIObservation observation, string currentKey, LifeSelection selection, AIBase.ChestMem memory, out string noWay)
    {
        var result = new List<AICandidate>(); noWay = null; if (memory == null || Gate(world, player) != null) return result;
        if (observation == null) observation = AIObservation.Take(world, player, false);
        string where = $"chest:{memory.tile.x},{memory.tile.y}"; string route = ErrandRoute(world, player, memory, out int routeSteps);   // 검수 1 F2
        if (routeSteps < 0) { noWay = ErrandNoWayText(where, route); return result; }   // 실기3 결함 4: the errand would fail at once
        AICraft.ParseItem(selection.Item, out ObjectID wanted);
        // 가방상자 실기4 결함 2 (3b #112, areas store1): the life path has no item step, so a store goal that names its item
        // (IronSword, IronHelm) came here unnamed and the 'unnamed store only of storable kinds' rule dropped it — the goal's
        // item is the wanted one (the other kinds were separate one-unit leaves beside it, no progress)
        if (wanted == ObjectID.None && selection.Mode == "store" && selection.MatchesGoal && selection.Goal is AIGoal named && named.kind == GoalKind.Store && named.item != ObjectID.None) wanted = named.item;
        void Add(AIInventoryMove move, ObjectID item)
        {
            if (move?.mode == "errand_take" && selection.Slot >= 0)
            {
                move.errandSlot = selection.Slot; move.errandExactSlot = true; move.unconfirmedNamed = true; move.key += ":s" + selection.Slot;
            }
            if (move == null || move.key == currentKey || Stale(world, player, move) != null) return;
            var life = selection.Copy(); if (item != ObjectID.None) life.Item = item.ToString(); if (move.from >= 0) life.Slot = move.from; life = AILife.Resolve(life);
            if (AILife.RequestSatisfied(life)) return;
            life.OfferedCount = move.count;
            var c = MenuCandidate(move); c.life = life; c.progress = life.MatchesGoal; result.Add(c);
        }
        if (selection.Mode == "take")
        {
            if (memory.openedUnix == 0)
            {
                Add(ErrandMove("errand_look", memory, ObjectID.None, -1, 1, -1, default, $"상자 {where} 내용 모름 — 가서 열어보기: 고르면 그 상자로 걸어가 열어 지금 내용을 기억함(물품은 옮기지 않음). {route}"), ObjectID.None);
                return result;
            }
            foreach (var kv in memory.items)
            {
                if (kv.Value <= 0 || wanted != ObjectID.None && kv.Key != wanted) continue;
                int n = selection.RequestedCount > 0 ? math.min(selection.RequestedCount, kv.Value) : kv.Value;
                Add(ErrandMove("errand_take", memory, kv.Key, -1, n, -1, default, $"상자 {where}에서 {kv.Key} {n}개 꺼내기 — 고르면 그 상자로 걸어가 열고 꺼내 가방에 넣음. 기억 {kv.Key} {kv.Value}개({AIBase.ContentsWhen(memory)}), {route}. 도착해 기억보다 적으면 꺼내지 않고 지금 내용을 알림"), kv.Key);
            }
            return result;
        }
        foreach (int slot in CarriedSlots(world, player))
        {
            if (!Read(world, player, slot, out var item) || item.objectID == ObjectID.None || wanted != ObjectID.None && item.objectID != wanted || selection.Slot >= 0 && selection.Slot != slot) continue;
            // 검수 1 F8 (2026-11-10): the storage rules of the bound path — an unnamed store only of what AIBase.BareStoreTakes says, and the
            // goal's reserve (keep) stays in the bag
            int keep = selection.MatchesGoal && selection.Goal is AIGoal bound ? bound.keep : -1;
            if (wanted == ObjectID.None && selection.Slot < 0 && !AIBase.BareStoreTakes(world, item.objectID, item.variation)) continue;
            int n = AIInventoryRules.MoveCount(Available(world, player, item.objectID), Quantity(item), selection.RequestedCount, keep);
            if (n <= 0) continue;
            Add(ErrandMove("errand_store", memory, item.objectID, item.variation, n, slot, item, $"{SlotName(world, player, slot)} {item.objectID} {n}개를 상자 {where}에 넣기 — 고르면 그 상자로 걸어가 열고 넣음. 기억 빈 칸 {memory.free}/{memory.slots}({(memory.openedUnix == 0 ? "연 적 없음" : AIBase.ContentsWhen(memory))}), {route}. 도착해 자리가 모자라면 넣지 않고 지금 내용을 알림"), item.objectID);
        }
        return result;
    }
    public static AICandidate ExactCandidate(World world, Entity player, AIObservation observation, string currentKey, LifeSelection selection)
    {
        if ((selection.Mode != "store" && selection.Mode != "take") || string.IsNullOrEmpty(selection.Where) || selection.Slot < 0) return null;
        var memory = AIBase.KnownChests().Find(c => selection.Where == $"chest:{c.tile.x},{c.tile.y}");   // 기지 자원 동기화 #22
        if (memory == null) return null;
        var chest = AIChestPair.Visible(world, player, memory);
        if (chest == null || S.openChest != chest.entity || chest.dist > AIBase.ChestReach)
        {
            var errands = LifeErrands(world, player, observation, currentKey, selection, memory, out _);
            return errands.Count > 0 ? errands[0] : null;
        }
        bool store = selection.Mode == "store";
        Entity source = store ? player : chest.entity;
        var inventory = world.EntityManager.GetBuffer<InventoryBuffer>(chest.entity, true); if (inventory.Length == 0) return null;
        int start = store ? MainStart(world, player) : inventory[0].startIndex;
        int end = store ? MainEnd(world, player) : start + inventory[0].size;
        int sourceSlot = store ? selection.Slot : start + selection.Slot;
        if (sourceSlot < start || sourceSlot >= end || !Read(world, source, sourceSlot, out var sourceItem) || sourceItem.objectID == ObjectID.None) return null;
        if (!store && !LifeGoalPath.Selector(selection.Item, sourceItem.objectID.ToString())) return null;
        var resolved = selection.Copy(); resolved.Item = sourceItem.objectID + "#v" + sourceItem.variation; resolved = AILife.Resolve(resolved);
        if (AILife.RequestSatisfied(resolved)) return null;
        var result = CandidatesFor(world, player, observation, currentKey, LifeQuery(resolved), resolved.MatchesGoal ? resolved.Goal as AIGoal : null);
        var candidate = result.Find(c => c.inventory != null && c.inventory.mode == selection.Mode && c.inventory.from == sourceSlot);
        if (candidate != null) { candidate.life = resolved.Copy(); candidate.life.OfferedCount = candidate.itemCount; }
        return candidate;
    }
    private static bool IsChosen(World world, Entity player, AIInventoryMove m)
    {
        if (m.mode != "hold" || m.from != m.to) return false;
        var info = Info(m.beforeFrom); var h = info != null && AIHandCapabilities.Mines(info.objectType.ToString(), m.beforeFrom.objectID.ToString()) && !AIHandCapabilities.IsWeapon(info.objectType.ToString()) ? S.mining : WeaponHand();
        return h != null && h.slot == m.from && Identity(h.item, m.beforeFrom);
    }
    internal static int2 ChestTile(AIBase.ChestMem chest) => chest.tile;   // AIChestAreas key (review I3)
    internal static int Available(World world, Entity entity, ObjectID filter, int sourceSlot = -1)
    {
        int n = 0;
        for (int i = MainStart(world, entity); i < MainEnd(world, entity); i++)
            if ((sourceSlot < 0 || sourceSlot == i) && Read(world, entity, i, out var item) && item.objectID != ObjectID.None && (filter == ObjectID.None || filter == item.objectID)) n += Quantity(item);
        return n;
    }
    private static int StoreRemaining(World world, Entity player, AIGoal goal)
    {
        int eligible = 0;
        for (int i = MainStart(world, player); i < MainEnd(world, player); i++)
        {
            if ((goal.slot >= 0 && goal.slot != i) || !Read(world, player, i, out var item) || item.objectID == ObjectID.None || (goal.item != ObjectID.None && item.objectID != goal.item)) continue;
            if (goal.item == ObjectID.None && goal.slot < 0 && !AIBase.BareStoreTakes(world, item.objectID, item.variation)) continue;
            eligible += Quantity(item);
        }
        ObjectID filter = goal.item;
        if (filter == ObjectID.None && goal.slot >= 0 && Read(world, player, goal.slot, out var selected)) filter = selected.objectID;
        int total = filter != ObjectID.None ? Available(world, player, filter) : eligible;
        return AIInventoryRules.MoveCount(total, eligible, 0, goal.keep);
    }
    internal static int MatchingCount(World world, Entity entity, ContainedObjectsBuffer expected)
    {
        if (world == null || !world.IsCreated) return -1;
        var em = world.EntityManager;
        if (!em.Exists(entity) || !em.HasBuffer<ContainedObjectsBuffer>(entity)) return -1;
        int n = 0;
        // Include equipment and cursor slots. Wearing or using received gear can change its
        // durability without changing which item was received.
        foreach (var item in em.GetBuffer<ContainedObjectsBuffer>(entity, true))
            if (Identity(item, expected)) n += Quantity(item);
        return n;
    }
    internal static bool BaseChestContext(World world, Entity player, int2 tile)
    {
        if (world == null || !world.IsCreated || !AIBase.ArrivedAtBase(world, player, out _)) return false;
        return AIBase.ChestsInView(world, player).Exists(c => math.all(AIBody.TileOf(c.pos) == tile) && c.dist <= AIBase.ChestReach && AIBase.Own(c) != null);
    }
    // 보관base-통합 (2026-11-26, 사용자 결정 "기지라고만 하면 코어쪽 우선" · 안 1 "한 곳으로 모으기"): THE one rule of 'this chest is the base
    // words' chest' (base · base:area:…) — every caller asks it (ChestWhere, AIBase.StoreChestFor · StoreRoomChests, the chest errand,
    // the life tree's list and AILife's match). A store: every chest in the main base's range (AIBase.InMainBase → the shared base
    // judgement, the LLM-judged base area when there is one, else the radius) wherever I stand. A take: the chest in reach at the base, as
    // before (design #11; with basestock.on ChestWhere adds the table's chests). world / player are read only for a take.
    internal static bool BaseWhereChest(World world, Entity player, bool store, int2 tile) => store ? AIBase.InMainBase(tile) : BaseChestContext(world, player, tile);
    internal static bool BaseWhereChest(World world, Entity player, AIGoal g, int2 tile) => g != null && BaseWhereChest(world, player, g.kind == GoalKind.Store, tile);
    // 보관base-통합 검수 사소 3: the same rule with the goal's where — a base area ("base:area:x,y,s") also keeps to that area (BaseAreaHolds),
    // in this one place: ChestWhere, AIBase.StoreChestFor · StoreRoomChests and the chest errand ask it (no area check of their own)
    internal static bool BaseWhereChest(World world, Entity player, bool store, string where, int2 tile) => BaseAreaHolds(where, tile) && BaseWhereChest(world, player, store, tile);
    // the base words' area part: "base" any tile; "base:area:…" the tiles of that area (AIChestAreas.Holds = InArea's rule); not base words: true
    internal static bool BaseAreaHolds(string where, int2 tile) => !IsBaseWhere(where) || where == "base" || AIChestAreas.Holds(where.Substring(5), tile);
    // 보관base-통합: THE one 'at the base' gate of the base words (where not base words: true) — Core AIBaseStockTake.BaseGate: a store
    // never (its chests are the main base's range, from anywhere); a take stands at the core (AIBase.ArrivedAtBase) to list its chests, and
    // to be done (forDone) unless basestock.on. Asked by GoalDone, StallNote, the life tree's list and ChestCandidates, AIBase's visible store row
    internal static bool AtBaseFor(World world, Entity player, string where, bool store, bool forDone = false)
        => !IsBaseWhere(where) || !AIBaseStockTake.BaseGate(true, !store, forDone) || AIBase.ArrivedAtBase(world, player, out _);
    // "base", or an area under base ("base:area:x,y,s", the life tree's base area step): the base context applies.
    internal static bool IsBaseWhere(string where) => where == "base" || where != null && where.StartsWith("base:", StringComparison.Ordinal) && AIChestAreas.IsArea(where.Substring(5));
    private static bool InArea(string area, AIBase.ChestMem chest) => AIChestAreas.Within(new List<AIBase.ChestMem> { chest }, ChestTile, area).Count == 1;
    // 기지 자원 원칙 ③-1 (2026-11-15, HEAD 결정 · live-k5/principle-gap.md 3-2): takeItem — the item of a take goal (None: a store or any
    // other caller, the where as before). With basestock.on a take's "base" / "base:area:…" also holds every main-base chest of the base
    // stock table (the errand walks to it from anywhere). Off: no table copies — as before.
    // store — a store goal's "base" / "base:area:…" is BaseWhereChest's store rule: every chest in the main base's range wherever I stand
    // (기지 선택 base 범위 · 보관base-통합, 사용자 결정 "llm이 지정 안하고 기지라고만 하면 코어쪽 우선"; design #11's 'the chest in reach at the
    // core' is the take's only now). A take and every other caller (store false): as before
    internal static bool ChestWhere(World world, Entity player, string where, AIBase.ChestMem chest, ObjectID takeItem = ObjectID.None, bool store = false, HashSet<int2> visibleTiles = null, long nowUnix = 0)
    {
        if (string.IsNullOrEmpty(where) || where == "null") return store || takeItem == ObjectID.None || IsActiveTakeChest(world, player, chest, visibleTiles, nowUnix);
        if (AIBasePick.Is(where)) return AIBase.InPickedBase(where, chest.tile);
        if (IsBaseWhere(where)) return BaseTableTake(chest, takeItem) && BaseAreaHolds(where, chest.tile) || BaseWhereChest(world, player, store, where, chest.tile);
        if (AIChestAreas.IsArea(where)) return InArea(where, chest);
        return where == $"chest:{chest.tile.x},{chest.tile.y}";
    }
    // ③-1: a main-base chest of the table, for a take
    private static bool BaseTableTake(AIBase.ChestMem chest, ObjectID takeItem) => chest != null && takeItem != ObjectID.None && AIBaseStockTake.BaseTableTake(true, true, chest.fromTable, AIShare.SharedBases(), chest.tile.x, chest.tile.y);
    // the take item ChestWhere is asked with for goal g (None: not a take)
    internal static ObjectID TakeItem(AIGoal g) => g != null && g.kind == GoalKind.Take ? g.item : ObjectID.None;
    // A move of a take goal whose base where holds its chest as a main-base table chest skips the arrived-at-base check.
    private static bool BaseTableTakeMove(World world, Entity player, AIInventoryMove m)
    {
        if (TakeItem(m.goal) == ObjectID.None || !IsBaseWhere(m.goal.where)) return false;
        var mine = AIBase.Own(AIBase.ChestsInView(world, player).Find(c => c.entity == m.chest));
        var table = mine == null ? null : AIBase.KnownChests().Find(c => c.fromTable && c.id == mine.id && math.all(c.tile == mine.tile));
        return table != null && ChestWhere(world, player, m.goal.where, table, m.goal.item);
    }
    // 가방상자 실기3 결함 1: the chest the current store (mode "store") / take (mode "take") goal names, null none
    internal static string GoalChestWhere(string mode, out int2 tile)
    {
        tile = default; var g = AIGoals.Goal;
        if (!OwnsGoal(g) || !(g.kind == GoalKind.Store && mode == "store" || g.kind == GoalKind.Take && mode == "take")) return null;
        return AIChestAreas.GoalChest(g.where, out tile) ? g.where : null;
    }
    // A store/take where the upper plan or a host order may name: base, a remembered chest's chest:x,y, or an area id
    // (area:x,y,s / base:area:x,y,s) holding at least one remembered chest (review-3 R1).
    private static bool KnownChestWhere(string where)
    {
        if (string.IsNullOrEmpty(where) || where == "base") return true;
        if (AIBasePick.Is(where)) return AIBase.PickedBaseKnown(where);   // 기지 선택: a base of the world now (its chests may be none: the step says so)
        string area = AIChestAreas.AreaOf(where);
        if (area != null) return AIBase.KnownChests().Exists(c => InArea(area, c));   // 기지 자원 동기화 #21 (R2): a table chest's identifier is a known one
        return AIBase.KnownChests().Exists(c => where == $"chest:{c.tile.x},{c.tile.y}");
    }
    internal static bool OwnChest(World world, Entity chest)
    {
        var em = world.EntityManager;
        if (!em.Exists(chest) || !em.HasComponent<InventoryAutoTransferEnabledCD>(chest) || !em.HasComponent<ObjectDataCD>(chest) || !em.HasComponent<LocalTransform>(chest) || !em.HasBuffer<ContainedObjectsBuffer>(chest) || !em.HasBuffer<InventoryBuffer>(chest)) return false;
        return AIBase.Own(new AIBase.ChestView { entity = chest, id = em.GetComponentData<ObjectDataCD>(chest).objectID, pos = em.GetComponentData<LocalTransform>(chest).Position }) != null;
    }
    internal static void Opened(Entity chest) { S.openChest = chest; }
    // Walk keys listed as an area's representative in this decision (review-5 G4).
    internal static HashSet<string> AreaRepWalks => S.areaRepWalks;   // per character (merge review L-6)
    public static bool IsAreaRepresentativeWalk(string key) => key != null && AreaRepWalks.Contains(key);
    internal static void CloseChest() { S.openChest = Entity.Null; }
    public static bool ChestIsOpen => S.openChest != Entity.Null;   // read-only: a chest an errand (or a goal-bound inspect) has open
    // the tiles of the chests the other members have open now (their errand at it) — read only
    internal static List<(int x, int y)> OpenChestTilesOfOthers(World world)
    {
        var l = new List<(int x, int y)>(); var me = AIAgent.Cur; var em = world.EntityManager;
        foreach (var kv in States)
        {
            var c = kv.Value.openChest;
            if (ReferenceEquals(kv.Key, me) || c == Entity.Null || !em.Exists(c) || !em.HasComponent<LocalTransform>(c)) continue;
            var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(c).Position); l.Add((t.x, t.y));
        }
        return l;
    }
    // Menu data is made from actual slots, not the goal-filtered flat choices above. Each valid destination remains
    // a separate target; the first-fit helper is retained only for the legacy preparation path.
    internal static bool MenuChestOpened(World world, Entity player, Entity chest)
    {
        if (S.openChest != chest || !OwnChest(world, chest)) return false;
        return math.distance(AIBody.Pos(world, player).xz, world.EntityManager.GetComponentData<LocalTransform>(chest).Position.xz) <= AIBase.ChestReach;
    }
    internal static Entity MenuVisibleChest(World world, Entity player, AIBase.ChestMem memory)
    {
        var view = AIChestPair.Visible(world, player, memory);
        return view?.entity ?? Entity.Null;
    }
    private static AIBase.ChestView VisibleKnownChest(List<AIBase.ChestView> visible, AIBase.ChestMem memory)
        => visible.Find(c => c.id == memory.id && math.all(AIBody.TileOf(c.pos) == memory.tile) && AIBase.Own(c) != null);
    internal static AICandidate MenuCandidate(AIInventoryMove move) => Candidate(move, move.goal != null);
    private static string MenuKey(AIInventoryMove m) =>
        $"inventory:{m.mode}:{m.fromEntity.Index}:{m.from}:{m.toEntity.Index}:{m.to}:{m.count}:{(int)m.beforeFrom.objectID}:{m.beforeFrom.variation}:{m.beforeFrom.auxDataIndex}:{m.beforeFrom.amount}:{m.beforeFrom.variationUpdateCount}";
    private static string MenuNormalizedKey(AIInventoryMove m) =>
        $"inventory:{m.mode}:#:#:#:#:#:#:#:#:#:#";
    // the known chest whose visible chest is that entity: only the memories of the entity's own kind and tile are asked
    // (no entity: the memories none is visible for, as the whole list asked)
    private static AIBase.ChestMem MenuChestMemory(World world, Entity player, Entity chest)
    {
        var em = world.EntityManager; bool any = chest == Entity.Null;
        if (!any && (!em.Exists(chest) || !em.HasComponent<ObjectDataCD>(chest) || !em.HasComponent<LocalTransform>(chest))) return null;
        var id = any ? ObjectID.None : em.GetComponentData<ObjectDataCD>(chest).objectID; var tile = any ? default : AIBody.TileOf(em.GetComponentData<LocalTransform>(chest).Position);
        return AIChestMatch.First(AIBase.KnownChests(), any, x => x.id == id && math.all(x.tile == tile), x => MenuVisibleChest(world, player, x) == chest);
    }
    static int _menuGoalId = -1;
    internal static AIGoal MenuGoal(World world, Entity player, AIInventoryMove move)
    {
        if (_menuGoalId < 0) _menuGoalId = AIFrameProf.Id("inv.menugoal");
        using (new AIFrameProf.Scope(_menuGoalId)) return MenuGoalNow(world, player, move);
    }
    private static AIGoal MenuGoalNow(World world, Entity player, AIInventoryMove move)
    {
        var g = AIGoals.Goal;
        if (!OwnsGoal(g) || !ReferenceEquals(S.goal, g) || S.done || g.slot >= 0 && g.slot != GoalSourceSlot(world, move) || g.item != ObjectID.None && g.item != move.beforeFrom.objectID) return null;
        bool mode = g.kind == GoalKind.Equip && move.mode == "equip" || g.kind == GoalKind.Unequip && move.mode == "unequip" ||
            g.kind == GoalKind.Hold && move.mode == "hold" || g.kind == GoalKind.Store && move.mode == "store" ||
            g.kind == GoalKind.Take && move.mode == "take" || g.kind == GoalKind.Drop && move.mode == "drop" || g.kind == GoalKind.Give && move.mode == "give" ||
            g.kind == GoalKind.Use && move.mode == "use";
        if (!mode) return null;
        if (move.mode == "equip" && !WantsSlot(g.where, move.destination)) return null;
        if (move.mode == "unequip")
        {
            var slot = GearSlots(world, player).Find(x => x.slot == move.from);
            if (!MatchesUnequipGear(g, slot.slot, slot.name, move.beforeFrom.objectID)) return null;
        }
        if (move.mode == "hold" && g.where != "hand" && !WantsSlot(g.where, move.destination)) return null;
        if (move.IsChestTransfer)
        {
            var memory = MenuChestMemory(world, player, move.chest);   // 기지 자원 동기화 #24
            if (memory == null || !ChestWhere(world, player, g.where, memory, TakeItem(g), g.kind == GoalKind.Store)) return null;   // 기지 자원 원칙 ③-1: a take's where
        }
        if (move.mode == "give" && Recipient(world, player, g.where)?.entity != move.recipient) return null;
        return g;
    }
    internal static int MenuRequestedCount(AIGoal goal) => goal != null && goal.count > 0 ? math.max(0, goal.count - S.moved) : 0;
    // 2026-11-08 빈 선택지 B4: items whose own game use is the held secondary (eat / cast) or an instrument note.
    // ---- 상자 심부름 (상자 트리 재설계, 사용자 결정 2026-11-10): chest work chosen to the end from afar
    internal static bool Errand(string mode) => mode != null && mode.StartsWith("errand_", StringComparison.Ordinal);
    // 검수 1 F2: the way to a remembered chest as the errand walks it, in the move choices' words (known way, walls, time);
    // steps = the known way's tiles (0 within reach, -1 no known way)
    internal static string ErrandRoute(World world, Entity player, AIBase.ChestMem memory, out int steps, bool recordFound = true)
        => ErrandRoute(world, player, memory, out steps, out _, recordFound);
    // noWayWhy: the walk's own words when no way is known ("" otherwise); recordFound=false skips AIChestWay.Found mutations for probes.
    internal static string ErrandRoute(World world, Entity player, AIBase.ChestMem memory, out int steps, out string noWayWhy, bool recordFound = true, AITunnel.MaterialPlans materialPlans = null)
    {
        steps = -1; noWayWhy = "";
        var view = AIChestPair.Visible(world, player, memory, own: false);
        if (view != null && view.dist <= AIBase.ChestReach)
        {
            steps = 0;
            if (recordFound && view.dist <= AIBase.ChestReach) AIChestWay.Found(memory.tile);
            return "상자가 손 닿는 곳에 있음";
        }
        var stands = ChestStands(world, player, memory, out _);
        var plan = AIApproach.FirstCached(world, player, stands, out _, out string why, materialPlans);
        if (AIWayLayer.Memory.PlanResult(memory.tile, plan, $"chest:{memory.tile.x},{memory.tile.y}", ref why) == WayPlanSays.None) plan = null;   // a pocket's first leg is no way to the chest
        if (plan != null && plan.noCloser) { why = AIWayMemory.EnclosedWords(plan.frontWords); plan = null; }
        if (plan == null) { noWayWhy = why ?? ""; return $"아는 길 없음({why})"; }
        if (recordFound && AIChestWay.Reaches(plan)) AIChestWay.PlanFound(memory.tile);   // route planning clears PlanNone only while preserving walk-failure records
        steps = plan.path.Count;
        return AIWayLayer.Facts.ErrandRouteWords(world, player, memory.tile, plan);
    }
    // 가방상자 실기4 결함 6: where the errand's walk to a remembered chest ends — the known walkable tiles round it, or, when it
    // has none (walls on every side), the known wall tiles round it (wall: the walk digs that wall away, then the chest is
    // reached). ErrandRoute and the errand's own walk ask this one list.
    internal static List<int2> ChestStands(World world, Entity player, AIBase.ChestMem memory, out bool wall)
    {
        var station = new AIMemory.Station { id = memory.id, tile = memory.tile };
        var stands = AICraft.StandTilesFor(world, player, station);
        wall = false; if (stands.Count > 0) return stands;
        stands = AICraft.RootStandTilesFor(world, player, station);
        if (stands.Count > 0) return stands;
        stands = AICraft.WallTilesFor(world, player, station);
        wall = stands.Count > 0; return stands;
    }

    // Returns true when any cardinal neighbor of center is neither observed in AITravel nor currently visible.
    internal static bool HasUnseenCardinalNeighbor(World world, Entity player, int2 center)
    {
        float3 pos = AIBody.Pos(world, player);
        int2[] dirs = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
        for (int i = 0; i < dirs.Length; i++)
        {
            int2 n = center + dirs[i];
            if (!AITravel.Known(n) && !AIVision.CanSee(pos, n)) return true;
        }
        return false;
    }
    // 가방상자 실기3 결함 4 (3b #542, S8c 173 times): an errand to a chest with no known way fails at once (its walk plans the same
    // way, AIApproach.FirstCached) — it is no execution choice; the step says this instead. route: ErrandRoute's words.
    internal static string ErrandNoWayText(string where, string route) => $"상자 {where}로 가는 {route} — 이 상자 심부름은 지금 실행 선택지 없음";
    internal static AIBase.ChestMem ErrandMemory(AIInventoryMove m) => AIBase.KnownChests().Find(c => c.id == m.errandChest && math.all(c.tile == m.errandTile));
    // Units of an item kind in a chest now (variation -1 = any variation).
    internal static AIInventoryMove ErrandMove(string mode, AIBase.ChestMem memory, ObjectID item, int variation, int count, int from, ContainedObjectsBuffer source, string label)
    {
        int remembered = memory != null && item != ObjectID.None && memory.items != null && memory.items.TryGetValue(item, out int r) ? r : -1;
        return new AIInventoryMove { mode = mode, label = label, errandTile = memory.tile, errandChest = memory.id, errandItem = item, errandVariation = variation, errandRemembered = remembered,
            count = math.max(1, count), from = from, beforeFrom = source, key = $"inventory:{mode}:{memory.tile.x},{memory.tile.y}:{(int)item}:{variation}:{from}:{count}", normalizedKey = $"inventory:{mode}:#,#:#:#:#:#" };
    }
    // D7, 검수 1 F1 정정 (2026-11-10): only the leash is cast without being consumed (Casting.cs ThrowLeash). A scanner and a
    // summoning idol (ScannerCD) are consumed when they work (Casting.cs Scan / SummonEntity make ScanRequestCD
    // consumeItemFromInventory = true; PugScanServerSystem.cs:243-253 and 793-803 take one).
    internal static bool CastWithoutConsuming(World world, ContainedObjectsBuffer item) => item.objectID == ObjectID.Leash;
    internal static bool ScanItem(World world, ContainedObjectsBuffer item)
    {
        var prefab = Prefab(world, item); var em = world.EntityManager;
        return prefab != Entity.Null && em.HasComponent<ScannerCD>(prefab);
    }
    internal static bool UseKind(ObjectInfo info) => info != null && (info.objectType == ObjectType.Eatable || info.objectType == ObjectType.CastingItem || info.objectType == ObjectType.Instrument);
    private static AIInventoryMove CrossSwap(World world, Entity from, Entity to, int fromSlot, int toSlot, string mode, string destination, string label, Entity chest)
    {
        if (!Read(world, from, fromSlot, out var a) || !Read(world, to, toSlot, out var b)) return null;
        return new AIInventoryMove { mode = mode, swap = true, label = label + $", 이전 {Text(b)} → 출발 칸", fromEntity = from, toEntity = to, from = fromSlot, to = toSlot, beforeFrom = a, beforeTo = b, destination = destination, chest = chest };
    }
    private static List<int> HotbarTargets(World world, Entity player) { var l = new List<int>(); for (int i = MainStart(world, player); i < math.min(10, MainEnd(world, player)); i++) l.Add(i); return l; }
    static int _menuMovesId = -1;
    internal static List<AIInventoryMove> MenuMoves(World world, Entity player, Entity source, int sourceSlot, string mode, Entity chest, Entity recipient, string recipientName, int count)
    {
        if (_menuMovesId < 0) _menuMovesId = AIFrameProf.Id("inv.menumoves");
        using (new AIFrameProf.Scope(_menuMovesId)) using (AIChestPair.Pick(world, player)) return MenuMovesNow(world, player, source, sourceSlot, mode, chest, recipient, recipientName, count);
    }
    private static List<AIInventoryMove> MenuMovesNow(World world, Entity player, Entity source, int sourceSlot, string mode, Entity chest, Entity recipient, string recipientName, int count)
    {
        var result = new List<AIInventoryMove>();
        if (!Read(world, source, sourceSlot, out var item) || item.objectID == ObjectID.None || count <= 0) return result;
        var info = Info(item); bool known = info != null;
        void Add(AIInventoryMove move)
        {
            if (move == null) return;
            move.goal = MenuGoal(world, player, move);
            if (count > MenuMaximum(world, player, move)) return;
            move.count = count; move.key = MenuKey(move); move.normalizedKey = MenuNormalizedKey(move);
            if (Stale(world, player, move) == null) result.Add(move);
        }
        bool fromPlayer = source == player, fromChest = !fromPlayer && source == chest && MenuChestOpened(world, player, chest);
        bool carried = fromPlayer && IsCarried(world, player, sourceSlot), gear = fromPlayer && IsGear(world, player, sourceSlot);
        string from = fromPlayer ? SlotName(world, player, sourceSlot) : $"상자 칸 {sourceSlot}";
        switch (mode)
        {
            case "equip":
                if (!known) break;
                foreach (var slot in GearSlots(world, player)) if (slot.type == info.objectType && slot.slot != sourceSlot)
                {
                    if (carried) Add(SwapMove(world, player, mode, sourceSlot, slot.slot, slot.name, null));
                    else if (fromChest) Add(CrossSwap(world, chest, player, sourceSlot, slot.slot, mode, slot.name, $"상자에서 바로 착용 {Text(item)} {from} → 착용 {slot.name}({slot.slot})", chest));
                }
                break;
            case "unequip":
                // Any empty carried slot (main or another pouch, excluding the unequipped pouch's own slots) that accepts the item.
                if (gear) foreach (int i in UnequipTargetSlots(world, player, sourceSlot)) if (Read(world, player, i, out var empty) && empty.objectID == ObjectID.None)
                    Add(SwapMove(world, player, mode, sourceSlot, i, SlotName(world, player, i), null));
                break;
            case "hold": case "use":
                if (!known || mode == "use" && (!UseKind(info) || !carried)) break;
                if (mode == "hold" && carried && sourceSlot == HeldSlot(world, player)) break;   // 가방상자 실기결함 7: already in the hand (#809-#823)
                // 가방상자 실기3 결함 8: a hold only of a hand tool / tool (or the item a hold goal names), never into a hotbar slot
                // holding gear (the ChestHoldSlot rule; 3b-noswap: IronBar held into hotbar 0 pushed the IronHelm into the bag)
                if (mode == "hold" && !HoldKind(item.objectID, info.objectType.ToString())) break;
                foreach (int h in HotbarTargets(world, player))
                {
                    // 검수 2 고칠 것 3: the hotbar slot a hold goal names stays (the ChestHoldSlot rule), gear or not; the item's own slot
                    // is exempt only when it is carried (a chest slot index is no hotbar slot)
                    if (mode == "hold" && !(carried && h == sourceSlot) && !NamedHoldSlot(item.objectID, h) && Read(world, player, h, out var there) && Info(there) is ObjectInfo thereInfo && AIHandCapabilities.IsGearKind(thereInfo.objectType.ToString())) continue;
                    string label = mode == "use" ? "사용(" + (info.objectType == ObjectType.Instrument ? "연주" : info.objectType == ObjectType.Eatable ? "먹기" : "쓰기") + ")" : "손에 들기";
                    if (carried && h == sourceSlot) Add(new AIInventoryMove { mode = mode, label = $"{label} {Text(item)} 핫바 {h}", fromEntity = player, toEntity = player, from = h, to = h, beforeFrom = item, beforeTo = item, destination = "hotbar:" + h });
                    else if (carried) { var m = SwapMove(world, player, mode, sourceSlot, h, "hotbar:" + h, null); if (m != null) m.label = $"{label} — " + m.label; Add(m); }
                    else if (fromChest && mode == "hold") Add(CrossSwap(world, chest, player, sourceSlot, h, mode, "hotbar:" + h, $"상자에서 바로 손에 들기 {Text(item)} {from} → 핫바 {h}", chest));
                }
                break;
            case "move":
                // 2026-11-08 B8 (and B1 pouch): within carried slots. Empty or same stack → MoveAmount with a chosen
                // amount (split / merge); another item → whole-slot swap. An item without DB info only moves whole.
                if (!carried) break;
                foreach (int i in CarriedSlots(world, player))
                {
                    if (i == sourceSlot || !Read(world, player, i, out var target)) continue;
                    string to = SlotName(world, player, i);
                    bool merge = known && target.objectID != ObjectID.None && info.isStackable && Identity(item, target);
                    if (known && (target.objectID == ObjectID.None || merge))
                        Add(new AIInventoryMove { mode = mode, label = $"옮기기 {Text(item)} {count}개, {from} → {to}{(merge ? "(같은 물품에 합치기)" : "(빈 칸)")}", fromEntity = player, toEntity = player, from = sourceSlot, to = i, beforeFrom = item, beforeTo = target, count = count, destination = to });
                    else if (count == 1 && (target.objectID != ObjectID.None || !known))
                    {
                        var m = SwapMove(world, player, mode, sourceSlot, i, to, null);
                        if (m != null) { m.swap = true; m.label = $"자리 바꾸기 {Text(item)} {from} ↔ {to} {Text(target)}"; }
                        Add(m);
                    }
                }
                break;
            case "store": case "take":
            {
                if (!MenuChestOpened(world, player, chest)) break;
                if (mode == "store" && !(carried || gear) || mode == "take" && !fromChest) break;
                Entity target = mode == "store" ? chest : player;
                var em = world.EntityManager; if (!em.HasBuffer<InventoryBuffer>(target)) break;
                var inv = em.GetBuffer<InventoryBuffer>(target, true);
                var targets = new List<int>();
                if (target == player) targets = CarriedSlots(world, player);
                else if (inv.Length > 0) for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++) targets.Add(i);
                bool whole = gear || !known; // worn items and items without DB info move as a whole slot into an empty slot
                foreach (int i in targets) if (Read(world, target, i, out var beforeTo))
                {
                    string to = target == player ? SlotName(world, player, i) : $"상자 칸 {i}";
                    if (whole)
                    {
                        if (beforeTo.objectID != ObjectID.None || count != 1) continue;
                        Add(CrossSwap(world, source, target, sourceSlot, i, mode, to, $"{(mode == "store" ? "보관" : "꺼내기")} {Text(item)} 칸 전체, {from} → {to}", chest));
                    }
                    else Add(new AIInventoryMove { mode = mode, label = $"{(mode == "store" ? "보관" : "꺼내기")} {Text(item)} {count}개, {from} → {to}",
                        fromEntity = source, toEntity = target, from = sourceSlot, to = i, beforeFrom = item, beforeTo = beforeTo, chest = chest, count = count, destination = to });
                }
                break;
            }
            case "drop": case "give":
                if (!known || !(carried || gear) || gear && count != 1) break;
                Add(new AIInventoryMove { mode = mode, label = $"{Text(item)} {count}개 ({from}) {(mode == "drop" ? "현재 위치에 내려놓기" : recipientName + "에게 접근해 자연 드롭·수령 확인")}",
                    fromEntity = player, toEntity = player, from = sourceSlot, to = sourceSlot, beforeFrom = item, beforeTo = item, count = count, recipient = recipient, recipientName = recipientName ?? "" });
                break;
        }
        return result;
    }
    private static List<AICandidate> ChestCandidates(World world, Entity player, AIObservation observation, string key, AIGoal g, AIGoal progressGoal)
    {
        bool progress = progressGoal != null && ReferenceEquals(progressGoal, S.goal) && ReferenceEquals(progressGoal, AIGoals.Goal);
        var result = new List<AICandidate>(); if (progress && S.done) return result;
        if (!AtBaseFor(world, player, g.where, g.kind == GoalKind.Store))   // 보관base-통합 (A5): a store's base is the main base's range from anywhere — no core walk first
        {
            // Explicit base is a destination, not an alias for any remembered owned chest (a take).
            result.AddRange(AIBase.Candidates(world, player, observation, key, new AIGoal { kind = GoalKind.Home }));
            return result;
        }
        var visible = AIBase.ChestsInView(world, player); var memories = AIBase.KnownChests();   // 기지 자원 원칙 1c: a base chest is the table's (basestock.on)
        if (S.openChest != Entity.Null && (!world.EntityManager.Exists(S.openChest) || math.distance(AIBody.Pos(world, player).xz, world.EntityManager.GetComponentData<LocalTransform>(S.openChest).Position.xz) > AIBase.ChestReach)) S.openChest = Entity.Null;
        // Review-4 F2: the shared rule (AIChestAreas.Step). Up to 40 chests in the goal's scope each is a choice as before;
        // above that one per area of the life tree's own split of that scope (the open chest first, then the nearest),
        // and its route is not searched here (only when chosen). Every chest stays reachable through the life tree.
        // Review-5 G4: an area representative's walk is listed without its own route search here; the decision assembly
        // prepares every walk's route anyway (AIBrain PreparePlan) and drops a representative that has none (DropUnroutedRepresentatives).
        var scope = memories.FindAll(memory => ChestWhere(world, player, g.where, memory, TakeItem(g), g.kind == GoalKind.Store));   // 기지 자원 원칙 ③-1: a take's where
        // 보관base-통합 검수 사소 2: a base-words store — no 'any chest' line into the sorted base (AIShare.PrepStoreOk, the chest errand's rule)
        if (g.kind == GoalKind.Store && IsBaseWhere(g.where)) scope = scope.FindAll(memory => AIShare.PrepStoreOk(world, memory.tile.x, memory.tile.y));
        string parent = AIChestAreas.AreaOf(g.where);
        float3 here = observation.pos;
        Entity openChest = S.openChest;
        // Review-5 G1: the area's chest is chosen by what is remembered of it — a take prefers a chest seen holding the item,
        // a store one with a free slot or a stack to join; unopened next; a chest seen useless for this goal last — then the
        // open chest (only when not known useless), then distance. So an opened full / empty chest hands its small area to
        // the next chest at the next decision. This only orders the one shown per area; nothing is removed.
        int Use(AIBase.ChestMem m)
        {
            if (m.openedUnix == 0) return 1;
            if (g.kind == GoalKind.Take) return g.item != ObjectID.None && m.items.TryGetValue(g.item, out int n) && n > 0 ? 0 : 2;
            return m.free > 0 || g.item != ObjectID.None && m.items.ContainsKey(g.item) ? 0 : 2;
        }
        var step = AIChestAreas.Step(scope, ChestTile, parent, m =>
        {
            int use = Use(m);
            bool open = openChest != Entity.Null && visible.Exists(c => c.entity == openChest && math.all(AIBody.TileOf(c.pos) == m.tile));
            return open && use < 2 ? -1f : use * 100000f + math.distance(here.xz, (float2)m.tile);
        });
        foreach (var (memory, area) in step)
        {
            string areaNote = area == null ? "" : $" {area.id} 구역(상자 {area.items.Count}개)의 대표(기억 내용상 이 일에 쓸모 있어 보이는 것 먼저, 그다음 가까운 것); 그 구역의 다른 상자는 생활 보관/꺼내기에서 구역을 골라 고름";
            var chest = VisibleKnownChest(visible, memory);
            if (chest == null)
            {
                var stands = AICraft.StandTilesFor(world, player, new AIMemory.Station { id = memory.id, tile = memory.tile });
                int2 stand;
                if (area == null)
                {
                    var route = AIApproach.FirstCached(world, player, stands, out stand, out _);
                    if (route == null) continue;
                }
                else
                {
                    if (stands.Count == 0) continue;
                    stand = stands[0]; foreach (var t in stands) if (math.distance(here.xz, (float2)t) < math.distance(here.xz, (float2)stand)) stand = t;
                }
                var walk = AIApproach.WalkCandidate(stand, $"상자 {memory.id}", true);
                if (walk.key != key && !result.Exists(r => r.key == walk.key)) { result.Add(walk); if (area != null) AreaRepWalks.Add(walk.key); }
                continue;
            }
            if (S.openChest != chest.entity || chest.dist > AIBase.ChestReach)
            {
                var inspect = new AIInventoryMove { mode = "inspect", key = "inventory:inspect:" + chest.entity.Index + "." + chest.entity.Version, normalizedKey = "inventory:inspect:#", label = $"상자 chest:{memory.tile.x},{memory.tile.y}에 다가가 열어 살펴보기(현재 내용은 다음 판단에 관측){areaNote}", chest = chest.entity, fromEntity = player, toEntity = chest.entity, goal = progressGoal };
                if (inspect.key != key) result.Add(Candidate(inspect, true));
                continue;
            }
            var em = world.EntityManager; var ci = em.GetBuffer<InventoryBuffer>(chest.entity, true); if (ci.Length == 0) continue;
            bool storing = g.kind == GoalKind.Store;
            Entity source = storing ? player : chest.entity, target = storing ? chest.entity : player;
            int start = storing ? MainStart(world, player) : ci[0].startIndex;
            int end = storing ? MainEnd(world, player) : ci[0].startIndex + ci[0].size;
            for (int i = start; i < end; i++)
            {
                if ((g.slot >= 0 && g.slot != (storing ? i : i - start)) || !Read(world, source, i, out var item) || item.objectID == ObjectID.None || (g.item != ObjectID.None && item.objectID != g.item)) continue;
                if (storing && g.item == ObjectID.None && g.slot < 0 && !AIBase.BareStoreTakes(world, item.objectID, item.variation)) continue;
                int remaining = g.count > 0 ? g.count - (progress && ReferenceEquals(g, progressGoal) ? S.moved : 0) : 0; if (g.count > 0 && remaining <= 0) continue;
                int total = storing ? Available(world, player, item.objectID) : Quantity(item);
                int count = AIInventoryRules.MoveCount(total, Quantity(item), remaining, storing ? g.keep : 0);
                int dest = storing ? Destination(world, target, item, false, out int room) : CarriedDestination(world, player, item, out room); count = math.min(count, room);
                if (!storing) count = ShareTakeCap(world, chest.entity, item.objectID, count, record: false);   // 공용생활 M4 (커밋 7)
                if (dest < 0 || count <= 0 || !Read(world, target, dest, out var beforeTo)) continue;
                var move = new AIInventoryMove { mode = storing ? "store" : "take", key = $"inventory:{(storing ? "store" : "take")}:{chest.entity.Index}.{chest.entity.Version}:{i}:{item.objectID}:v{item.variation}:{item.auxDataIndex}:{item.variationUpdateCount}:{dest}:{count}", normalizedKey = $"inventory:{(storing ? "store" : "take")}:#:#:{item.objectID}:v#:#:#:#:#", label = $"{(storing ? "보관" : "꺼내기")} {Text(item)} {count}개, 출발 슬롯 {i} → 목적 슬롯 {dest}, 상자 chest:{memory.tile.x},{memory.tile.y}{(storing && g.keep >= 0 ? $", 가방에 {g.keep}개 남김" : "")}", fromEntity = source, toEntity = target, from = i, to = dest, beforeFrom = item, beforeTo = beforeTo, count = count, goal = progressGoal, chest = chest.entity };
                if (move.key != key && Stale(world, player, move) == null) result.Add(Candidate(move, progress));
            }
        }
        return result;
    }
    internal static bool RecipientVisible(World world, Entity player, string name) => Recipient(world, player, name) != null;
    // 실행층 정비 ① 커밋 3 (design 2-6): the give / drop rows of the current goal, loaded for the ① rules (AIBrain.CraftScriptLoad,
    // only while they are in charge) — the ordinary build has them only under a chest-naming store / take (AIGoalFeatures)
    internal static List<AICandidate> ScriptDropRows(World world, Entity player, AIObservation observation, string key)
    {
        var g = AIGoals.Goal;
        if (Gate(world, player) != null || !OwnsGoal(g) || g.kind != GoalKind.Drop && g.kind != GoalKind.Give) return new List<AICandidate>();
        return DropCandidates(world, player, observation, key, g);
    }
    // A give selects the most durable items first. A drop selects the most worn items first.
    private static IEnumerable<int> GiveSlots(World world, Entity player, ObjectID item, bool drop = false)
    {
        int start = MainStart(world, player), end = MainEnd(world, player);
        var slots = new List<(int slot, int amount, int max)>();
        for (int i = start; i < end; i++) if (Read(world, player, i, out var x) && x.objectID == item && item != ObjectID.None) slots.Add((i, x.amount, AIGearState.MaxDurability(x)));
        foreach (int i in drop ? AIGearWear.DropOrder(slots) : AIGearWear.GiveOrder(slots)) yield return i;
    }
    private static List<AICandidate> DropCandidates(World world, Entity player, AIObservation observation, string key, AIGoal goal)
    {
        var result = new List<AICandidate>(); if (ReferenceEquals(S.goal, goal) && S.done) return result;
        var recipient = goal.kind == GoalKind.Give ? Recipient(world, player, goal.where) : null;
        if (goal.kind == GoalKind.Give && recipient == null) return result;
        foreach (int i in GiveSlots(world, player, goal.item, goal.kind == GoalKind.Drop))
        {
            if ((goal.slot >= 0 && goal.slot != i) || !Read(world, player, i, out var item) || item.objectID == ObjectID.None || item.objectID != goal.item) continue;
            int count = math.min(9999, math.min(Quantity(item), goal.count - S.moved)); if (count <= 0) continue;
            var move = new AIInventoryMove { mode = goal.kind == GoalKind.Give ? "give" : "drop", key = $"inventory:{(goal.kind == GoalKind.Give ? "give" : "drop")}:{i}:{count}:{recipient?.entity.Index ?? 0}", normalizedKey = $"inventory:{(goal.kind == GoalKind.Give ? "give" : "drop")}:#:#:#", label = $"{Text(item)} {count}개를 {(recipient == null ? "현재 위치 바닥에 내려놓기" : recipient.name + "에게 가까이 가서 바닥을 통해 건네기(실제 수령 확인 필요)")}", fromEntity = player, toEntity = player, from = i, to = i, beforeFrom = item, beforeTo = item, count = count, goal = goal, recipient = recipient?.entity ?? Entity.Null, recipientName = recipient?.name ?? "" };
            if (move.key != key && Stale(world, player, move) == null) result.Add(Candidate(move, true));
        }
        return result;
    }
    // The use goal's one row: its item in the slot it names, or (no slot) the first carried slot in CarriedSlots order holding
    // the item with a valid use move; of that slot's use moves (MenuMoves "use", bound to the goal) its own hotbar slot, else an
    // empty hotbar slot, else the first other. None for another goal, an unbound or already confirmed one (why null), or why
    // not: the bag gate, the named slot not holding the item, the item not carried, not a use kind, no hotbar move.
    internal static AICandidate ScriptUseRow(World world, Entity player, out string why)
    {
        why = null;
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Use || !ReferenceEquals(S.goal, g) || S.done) return null;
        why = Gate(world, player); if (why != null) return null;
        var sources = new List<int>();
        if (g.slot >= 0)
        {
            if (!IsCarried(world, player, g.slot) || !Read(world, player, g.slot, out var named) || named.objectID != g.item)
            {
                why = InvalidUseWhy(g.item, 0) ?? UseSlotMismatch(world, player, g);
                return null;
            }
            sources.Add(g.slot);
        }
        else foreach (int i in CarriedSlots(world, player)) if (Read(world, player, i, out var x) && x.objectID == g.item) sources.Add(i);
        if (sources.Count == 0) { why = InvalidUseWhy(g.item, 0) ?? $"가방·파우치에 {g.item}이 없음"; return null; }
        bool usable = false;
        int firstVar = 0; bool haveVar = false;
        foreach (int from in sources)
        {
            if (!Read(world, player, from, out var item)) continue;
            if (!haveVar) { firstVar = item.variation; haveVar = true; }
            if (!UseKind(Info(item))) continue;
            usable = true;
            AIInventoryMove best = null; int bestRank = int.MaxValue;
            foreach (var move in MenuMoves(world, player, player, from, "use", Entity.Null, Entity.Null, "", 1))
            {
                if (move.goal == null) continue;
                int rank = UseHotbarMoveRank(move);
                if (rank < bestRank) { best = move; bestRank = rank; }
            }
            if (best != null) { why = null; return MenuCandidate(best); }
        }
        why = usable ? $"{g.item}을 쓸 핫바 칸으로 옮길 수 있는 이동이 없음" : (InvalidUseWhy(g.item, firstVar) ?? $"{g.item}의 물품 정보를 확인할 수 없어 사용할 수 없음");
        return null;
    }
    private static string UseSlotMismatch(World world, Entity player, AIGoal g)
    {
        if (!IsCarried(world, player, g.slot)) return $"지정한 칸 {g.slot}은 가방·파우치 칸이 아님";
        return $"지정한 {SlotName(world, player, g.slot)}에 {g.item}이 없음(지금 {(Read(world, player, g.slot, out var x) ? Text(x) : "읽을 수 없음")})";
    }
    public static string CheckGoal(World world, Entity player, GoalKind kind, ObjectID item, int count, string where, int keep, int slot)
    {
        if (count < 0 && (kind == GoalKind.Take || kind == GoalKind.Drop || kind == GoalKind.Give)) count = 1;
        if (kind == GoalKind.Store || kind == GoalKind.Take) where = AIInventoryRules.ChestWhere(where);   // 실기3 결함 5: chest:<ID>@x,y is chest:x,y (AIGoals.SetGoal keeps that form)
        string gate = Gate(world, player); if (gate != null) return gate;
        if (kind == GoalKind.Store || kind == GoalKind.Take)
        {
            if (kind == GoalKind.Take && (item == ObjectID.None || count <= 0)) return "꺼낼 물품과 양수 개수 필요";
            if (kind == GoalKind.Store && item == ObjectID.None && slot < 0 && (count > 0 || keep >= 0)) return "보관 개수/남길 개수를 적용할 품목 지정 필요";
            if (AIBasePick.Is(where) && !AIBase.PickedBaseKnown(where)) return AIBasePick.UnknownWhy;   // 기지 선택
            if (!KnownChestWhere(where)) return "알고 있는 상자 식별자가 아님(chest:x,y, 기억한 상자가 든 구역 area:x,y,크기, 또는 기지 base:main·base:tile:x,y)";
            if (kind == GoalKind.Take && !IsBaseWhere(where) && !AIBase.KnownChests().Exists(c => ChestWhere(world, player, where, c))) return "지정 범위에 알고 있는 상자가 없음";
            if (kind == GoalKind.Store && slot >= 0 && (!IsMain(world, player, slot) || !Read(world, player, slot, out var selected) || selected.objectID == ObjectID.None || item != ObjectID.None && item != selected.objectID)) return "보관할 출발 가방 슬롯/물품이 없음";
            return null;
        }
        if (kind == GoalKind.Drop || kind == GoalKind.Give)
        {
            if (item == ObjectID.None || count <= 0) return "내려놓거나 전달할 물품과 양수 개수 필요";
            string recipientErr = kind == GoalKind.Give ? AIInventory.CheckGiveRecipient(world, player, where, out _, out _, out _, out _, out _) : null;
            bool none = Available(world, player, item, slot) <= 0;
            if (none) { if (recipientErr == null && slot < 0) AIStepShort.Mark(); return "지정 물품/출발 슬롯이 가방에 없음"; }
            if (recipientErr != null) return recipientErr;
            return null;
        }
        if (kind != GoalKind.Equip && kind != GoalKind.Unequip && kind != GoalKind.Hold) return "지원하지 않는 가방 동작";
        if (kind != GoalKind.Unequip && item == ObjectID.None) return "물품 지정 필요";
        if (kind == GoalKind.Unequip && item == ObjectID.None && string.IsNullOrEmpty(where) && slot < 0) return "해제할 물품 또는 착용 슬롯 지정 필요";
        if (slot >= 0 && !Read(world, player, slot, out _)) return "출발 슬롯 범위 밖";
        if (kind == GoalKind.Hold && !string.IsNullOrEmpty(where) && where != "hand" && !(where.StartsWith("hotbar:") && int.TryParse(where.Substring(7), out int h) && h >= 0 && h < 10)) return "손 목적지는 hand 또는 hotbar:0..9";
        if (kind != GoalKind.Hold && !string.IsNullOrEmpty(where) && !GearSlots(world, player).Exists(x => x.name == Canonical(where))) return "현재 활성 장비 슬롯 식별자가 아님";
        bool found = false;
        if (kind == GoalKind.Unequip)
        {
            foreach (var s in GearSlots(world, player)) if (WantsSlot(where, s.name) && (slot < 0 || slot == s.slot) && Read(world, player, s.slot, out var a) && a.objectID != ObjectID.None && (item == ObjectID.None || item == a.objectID)) found = true;
        }
        else
        {
            for (int i = MainStart(world, player); i < MainEnd(world, player); i++) if ((slot < 0 || slot == i) && Read(world, player, i, out var a) && a.objectID == item) found = true;
            // 사용자 플레이 3 E: an equip of what is worn already starts (and is done at once, GoalDone) instead of 'cannot start' (which holds the plan)
            if (!found && kind == GoalKind.Equip && HandAlready(world, player, kind, item, where, slot) != null) found = true;
            else if (found && kind == GoalKind.Equip) { string eqErr = CheckEquipType(world, player, item, slot); if (eqErr != null) return eqErr; }
        }
        return found ? null : "지정한 물품이 현재 요청한 가방/장비 슬롯에 없음";
    }

    public static string Stale(World world, Entity player, AIInventoryMove m) => StaleFact(world, player, m)?.Text;
    public static FailureReasonFact? StaleFact(World world, Entity player, AIInventoryMove m) => StaleFact(world, player, m, out _);
    internal static FailureReasonFact? StaleFact(World world, Entity player, AIInventoryMove m, out ErrandFailKind kind)
    {
        kind = ErrandFailKind.Other;
        if (m == null) return FailureReasonFact.Fixed("물품 선택 없음");
        if (m.goal != null && !ReferenceEquals(m.goal, AIGoals.Goal)) return FailureReasonFact.Fixed("이 물품 선택의 원래 목표가 이미 바뀜");
        if (Errand(m.mode)) return ErrandStaleFact(world, player, m, out kind);
        if (m.mode == "take" && m.goal?.kind == GoalKind.Take && !CurrentTake(world, player, m, m.goal))
            return FailureReasonFact.Fixed("꺼내기 목표의 출발 칸 또는 요청 잔량이 바뀜");
        if (!BaseTableTakeMove(world, player, m))   // 기지 자원 원칙 ③-1: a take's base where also holds a main-base table chest
            if (IsBaseWhere(m.goal?.where) && (m.mode == "inspect" || m.IsChestTransfer) && world.EntityManager.Exists(m.chest) && world.EntityManager.HasComponent<LocalTransform>(m.chest) && !BaseWhereChest(world, player, m.goal, AIBody.TileOf(world.EntityManager.GetComponentData<LocalTransform>(m.chest).Position))) return FailureReasonFact.Fixed("명시한 기지에서 현재 관측·조작할 상자 선택이 아님");
        string gate = Gate(world, player); if (gate != null) return FailureReasonFact.Fixed(gate);
        string barrier = AIMaintenance.SlotBarrier(world, player, m); if (barrier != null) return FailureReasonFact.Fixed(barrier);
        if (m.mode == "inspect") return OwnChest(world, m.chest) ? (FailureReasonFact?)null : FailureReasonFact.Fixed("상자가 사라졌거나 형식이 바뀜");
        if (AIInventoryBulk.Owns(m.mode)) return AIInventoryBulk.StaleFact(world, player, m);
        bool maintenance = m.IsForgeTransfer;
        bool chestSide = !maintenance && (m.fromEntity != player || m.toEntity != player);
        if (maintenance)
        {
            string pending = AIMaintenance.StaleMove(world, player, m); if (pending != null) return FailureReasonFact.Fixed(pending);
            var em = world.EntityManager;
            if (m.maintenance == null || m.goal != null || m.count != 1 || m.mode == AIInventoryMove.ForgePut && (!em.Exists(m.chest) || !em.HasComponent<ObjectDataCD>(m.chest) || em.GetComponentData<ObjectDataCD>(m.chest).objectID != ObjectID.UpgradeForge)) return FailureReasonFact.Fixed("정확한 자기 정비 투입/회수 대상이 아님");
            // D5 (2026-11-10 가방상자-결함수정): the forge UI's one slot is the player's own upgrade slot (UpgradeSlotCD,
            // UpgradeSlotHandler.cs:13-17); the forge only crafts (Create.Upgrade(player, player, forge, slot, …)).
            int upgradeSlot = UpgradeSlot(world, player);
            if (m.mode == AIInventoryMove.ForgePut && (m.fromEntity != player || m.toEntity != player || upgradeSlot < 0 || m.to != upgradeSlot || (!IsCarried(world, player, m.from) && !IsGear(world, player, m.from)))) return FailureReasonFact.Fixed("현재 자기 가방·파우치/활성 장비에서 자기 업그레이드 칸으로만 투입 가능");
            if (m.mode == AIInventoryMove.ForgeTake && (m.fromEntity != player || upgradeSlot < 0 || m.from != upgradeSlot || m.toEntity != player || !IsMain(world, player, m.to))) return FailureReasonFact.Fixed("자기 업그레이드 칸에서 현재 main 가방으로만 회수 가능");
        }
        if (chestSide)
        {
            // 2026-11-08: every chest is public (AIBase.Usable/Own); the chest must still be opened and within reach.
            if (!OwnChest(world, m.chest)) return FailureReasonFact.Fixed("상자가 사라졌거나 형식이 바뀜");
            if (math.distance(AIBody.Pos(world, player).xz, world.EntityManager.GetComponentData<LocalTransform>(m.chest).Position.xz) > AIBase.ChestReach) return FailureReasonFact.Fixed("상자를 조작할 거리 밖");
            if (S.openChest != m.chest) return FailureReasonFact.Fixed("먼저 상자를 열어 살펴봐야 함");
            bool toChest = m.fromEntity == player && m.toEntity == m.chest, fromChest = m.fromEntity == m.chest && m.toEntity == player;
            bool ok = m.mode == "store" && toChest && (IsCarried(world, player, m.from) || m.swap && IsGear(world, player, m.from)) ||
                m.mode == "take" && fromChest && IsCarried(world, player, m.to) ||
                (m.mode == "equip" || m.mode == "hold") && m.swap && fromChest;
            if (!ok) return FailureReasonFact.Fixed("허용된 가방/상자 이동과 선택이 다름");
            if (m.IsChestTransfer && Read(world, m.fromEntity, m.from, out var source)
                && (source.objectID != m.beforeFrom.objectID || Quantity(source) < m.count))
            {
                kind = fromChest ? ErrandFailKind.MissingItem : ErrandFailKind.NoItem;
                return FailureReasonFact.Fixed(fromChest ? "꺼내려던 상자 칸의 물품 수량 부족" : "보관하려던 가방 칸의 물품 수량 부족");
            }
            // 공용생활 M4 (1-8, 커밋 7): a take out of a base chest takes no more than I may use (others' claims and backed shares left out)
            if (m.mode == "take" && fromChest && ShareTakeCap(world, m.chest, m.beforeFrom.objectID, m.count, record: false, ignoreNoWay: m.salvageTake) < m.count)
            { kind = ErrandFailKind.ShareShort; return FailureReasonFact.Fixed("공용: 꺼낼 내 몫 부족"); }
            if (m.IsChestTransfer && Read(world, m.toEntity, m.to, out var destination)
                && SlotRoom(world, m.toEntity, m.to, m.beforeFrom, destination) < m.count)
            {
                kind = fromChest ? ErrandFailKind.BagNoRoom : ErrandFailKind.ChestFull;
                return FailureReasonFact.Fixed(fromChest ? "가방·파우치의 선택한 칸에 받을 공간 부족" : "상자의 선택한 칸에 넣을 공간 부족");
            }
        }
        if (m.IsAmountMove)
        {
            if (m.mode == "move" && (m.fromEntity != player || m.toEntity != player || !IsCarried(world, player, m.from) || !IsCarried(world, player, m.to) || m.from == m.to)) return FailureReasonFact.Fixed("가방·파우치 안 옮기기의 출발/목적 칸이 바뀜");
            if (!Read(world, m.fromEntity, m.from, out var from) || !from.EqualsExact(m.beforeFrom)) return FailureReasonFact.Fixed("이동의 출발 물품/상태가 바뀜");
            if (!CanRemove(world, m.fromEntity, m.from)) return FailureReasonFact.Fixed("출발 인벤토리의 물품 꺼내기가 제한됨");
            if (!Read(world, m.toEntity, m.to, out var to) || !to.EqualsExact(m.beforeTo)) return FailureReasonFact.Fixed("이동의 목적 슬롯/상태가 바뀜");
            if (m.count <= 0 || Quantity(from) < m.count || (to.objectID != ObjectID.None && (Info(from)?.isStackable != true || !Identity(from, to)))) return FailureReasonFact.Fixed("선택한 수량/중첩 조건이 바뀜");
            string allows = SlotAllows(world, m.toEntity, m.to, from); if (allows != null) return FailureReasonFact.Fixed(allows);
            if (maintenance && to.objectID != ObjectID.None) return FailureReasonFact.Fixed("정비 투입/회수의 선택 목적 슬롯이 더는 비어 있지 않음");
            if (m.mode == AIInventoryMove.ForgePut) { var capacity = CapacityAfterRemovalFact(world, player, m.from); if (capacity.HasValue) return capacity; }
            if (m.goal != null && m.mode == "store" && Available(world, player, from.objectID) - m.count < math.max(0, m.goal.keep)) { kind = ErrandFailKind.NoItem; return FailureReasonFact.Fixed("남길 수량보다 가방 물품이 줄어듦"); }
            return null;
        }
        if (!chestSide && (m.fromEntity != player || m.toEntity != player)) return FailureReasonFact.Fixed("아직 연결되지 않은 외부 인벤토리 동작");
        if (!Read(world, m.fromEntity, m.from, out var a) || !a.EqualsExact(m.beforeFrom)) return FailureReasonFact.Fixed("출발 슬롯의 물품/상태가 바뀜");
        if (!Read(world, m.toEntity, m.to, out var b) || !b.EqualsExact(m.beforeTo)) return FailureReasonFact.Fixed("목적 슬롯의 물품/상태가 바뀜");
        if (a.objectID == ObjectID.None) return FailureReasonFact.Fixed("출발 슬롯이 비어 있음");
        if (m.IsFloorMove)
        {
            if (m.mode == "drop" && (m.goal != null ? DropFor(m.goal)?.CanSend(m.count) != true : AIGoals.Goal?.kind == GoalKind.Drop))
                return FailureReasonFact.Fixed("내려놓기 목표의 남은 수량 또는 전송 상태가 바뀜");
            bool gearSource = IsGear(world, player, m.from);
            if (!(IsCarried(world, player, m.from) || gearSource) || m.count <= 0 || Quantity(a) < m.count || gearSource && m.count != 1) return FailureReasonFact.Fixed("내려놓을 가방·파우치·착용 물품/수량이 바뀜");
            if (gearSource) { var capacity = CapacityAfterRemovalFact(world, player, m.from); if (capacity.HasValue) return capacity; }
            if (m.mode == "give")
            {
                string targetWhere = !string.IsNullOrEmpty(m.goal?.where) ? m.goal.where : m.recipientName;
                var recipient = Recipient(world, player, targetWhere);
                if (recipient == null || recipient.entity != m.recipient) return FailureReasonFact.Fixed(AIGiveSpot.RecipientStaleWords);
            }
            return null;
        }
        var slots = GearSlots(world, player);
        bool sourceOk = m.fromEntity == player ? IsCarried(world, player, m.from) : chestSide;
        if (m.mode == "equip")
        {
            var info = Info(a);
            if (!sourceOk || info == null || m.toEntity != player || !slots.Exists(x => x.slot == m.to && x.type == info.objectType && x.name == m.destination)) return FailureReasonFact.Fixed("현재 장비 타입/활성 슬롯과 선택이 다름");
            if (PlayerController.ItemIsBroken(a.objectData)) return FailureReasonFact.Fixed("고장 난 장비");
        }
        else if (m.mode == "unequip")
        {
            if (!slots.Exists(x => x.slot == m.from) || !IsCarried(world, player, m.to) || b.objectID != ObjectID.None) return FailureReasonFact.Fixed("해제할 장비/빈 가방·파우치 칸이 바뀜");
        }
        else if (m.mode == "hold" || m.mode == "use")
        {
            var info = Info(a);
            if (!sourceOk || m.toEntity != player || m.to < 0 || m.to >= math.min(10, MainEnd(world, player)) || info == null || m.mode == "use" && !UseKind(info)) return FailureReasonFact.Fixed("현재 손에 들/쓸 물품이나 핫바 슬롯을 확인할 수 없음");
        }
        else if (m.mode == "move")
        {
            if (!m.swap || !IsCarried(world, player, m.from) || !IsCarried(world, player, m.to)) return FailureReasonFact.Fixed("가방·파우치 안 자리 바꾸기의 칸이 바뀜");
        }
        else if (m.IsChestTransfer)
        {
            if (!m.swap || b.objectID != ObjectID.None) return FailureReasonFact.Fixed("칸 전체 보관/꺼내기의 빈 목적 칸이 바뀜");
        }
        else return FailureReasonFact.Fixed("아직 연결되지 않은 가방 동작");
        if (m.from != m.to || m.fromEntity != m.toEntity)
        {
            if (!CanRemove(world, m.fromEntity, m.from) && !(m.fromEntity == player && IsGear(world, player, m.from))) return FailureReasonFact.Fixed("출발 인벤토리의 물품 꺼내기가 제한됨");
            string valid = SlotAllows(world, m.toEntity, m.to, a); if (valid != null) return FailureReasonFact.Fixed(valid);
            valid = SlotAllows(world, m.fromEntity, m.from, b); if (valid != null) return FailureReasonFact.Fixed(valid);
            var cap = CapacityAfterSwapFact(world, player, m); if (cap.HasValue) return cap;
        }
        return null;
    }
    internal static bool CanRemove(World world, Entity entity, int slot)
    {
        var em = world.EntityManager;
        if (!em.HasBuffer<InventoryBuffer>(entity)) return false;
        foreach (var inventory in em.GetBuffer<InventoryBuffer>(entity, true))
            if (slot >= inventory.startIndex && slot < inventory.startIndex + inventory.size) return !inventory.objectsGetLockedInPlace;
        return OwnSingleSlot(world, entity, slot);   // D1: a worn gear slot or the upgrade slot has no lock flag (no InventoryBuffer)
    }
    // 2026-11-10 가방상자-결함수정 D1/D5: the game adds every gear slot (head … pouch, pet, vanity, presets) and the upgrade
    // slot to the player's ContainedObjectsBuffer only, inside no InventoryBuffer (InventoryConverter.cs:45-57, 80-127,
    // 133). Such a slot is judged as the game's UI does: a gear slot by the slot kind / ObjectType pair
    // (InventoryUtility.ItemMatchesSlot), the upgrade slot (UpgradeSlotCD, the forge UI's one slot) by the maintenance rules.
    internal static int UpgradeSlot(World world, Entity entity)
    {
        var em = world.EntityManager;
        return em.Exists(entity) && em.HasComponent<UpgradeSlotCD>(entity) ? em.GetComponentData<UpgradeSlotCD>(entity).slotIndex : -1;
    }
    private static bool OwnSingleSlot(World world, Entity entity, int slot)
    {
        var em = world.EntityManager;
        return slot >= 0 && em.Exists(entity) && em.HasComponent<EquipmentCD>(entity) && (IsGear(world, entity, slot) || slot == UpgradeSlot(world, entity));
    }
    internal static bool ActiveSlotsMatch(World world, Entity player, AIInventoryMove move)
    {
        if (move.mode == "equip") return GearSlots(world, player).Exists(x => x.slot == move.to && x.name == move.destination);
        if (move.mode == "unequip") return GearSlots(world, player).Exists(x => x.slot == move.from);
        return true;
    }
    internal static string SlotAllows(World world, Entity entity, int slot, ContainedObjectsBuffer value)
    {
        if (value.objectID == ObjectID.None) return null;
        var em = world.EntityManager; if (!em.HasBuffer<InventoryBuffer>(entity)) return "인벤토리 설정 없음";
        if (OwnSingleSlot(world, entity, slot))
        {
            // D1: a gear slot takes only its own kind (ItemMatchesSlot); the upgrade slot's item is checked by AIMaintenance
            if (slot == UpgradeSlot(world, entity)) return null;
            var kind = Info(value);
            return kind != null && GearSlots(world, entity).Exists(x => x.slot == slot && x.type == kind.objectType) ? null : "장비 칸 종류와 물품 종류가 다름";
        }
        var iv = em.GetBuffer<InventoryBuffer>(entity, true); int inventory = -1, local = -1;
        for (int i = 0; i < iv.Length; i++) if (slot >= iv[i].startIndex && slot < iv[i].startIndex + iv[i].size) { inventory = i; local = slot - iv[i].startIndex; break; }
        if (inventory < 0) return "현재 활성 인벤토리 범위 밖";
        if (iv[inventory].cantAddObjectsToInventory) return "목적 인벤토리 넣기 제한";
        if (!em.HasBuffer<InventorySlotRequirementBuffer>(entity)) return null;
        var requirements = em.GetBuffer<InventorySlotRequirementBuffer>(entity, true); Entity prefab = Prefab(world, value); ulong tags = prefab != Entity.Null && em.HasComponent<ObjectCategoryTagsCD>(prefab) ? em.GetComponentData<ObjectCategoryTagsCD>(prefab).tagsBitMask : 0;
        foreach (var r in requirements)
        {
            if (r.inventoryIndex != inventory || (!r.requirementAppliesToAllSlots && r.slotIndex != local)) continue;
            var info = Info(value);
            if (r.denyLegendaryRarity && info != null && info.rarity == Rarity.Legendary && (prefab == Entity.Null || !em.HasComponent<OverrideLegendaryForSlotRequirementsCD>(prefab))) return "목적 슬롯의 전설 등급 제한";
            if (r.acceptsObjectsWithTags != 0 && (tags & r.acceptsObjectsWithTags) == 0) return "목적 슬롯 태그 조건 불일치";
            if (r.acceptsObjectIds.Length > 0) { bool found = false; foreach (var id in r.acceptsObjectIds) if (id == value.objectID) found = true; if (!found) return "목적 슬롯 품목 조건 불일치"; }
            break;
        }
        return null;
    }
    internal static Entity Prefab(World world, ContainedObjectsBuffer value)
    {
        if (value.objectID == ObjectID.None) return Entity.Null;
        var q = AIReadQuery<PugDatabase.DatabaseBankCD>.Of(world);
        return q.CalculateEntityCount() == 1 ? PugDatabase.GetPrimaryPrefabEntity(value.objectID, q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob, value.variation) : Entity.Null;
    }
    private static ExtraInventoryCD Extra(World world, ContainedObjectsBuffer item)
    {
        var em = world.EntityManager; Entity p = Prefab(world, item);
        if (p != Entity.Null && em.HasBuffer<LevelEntitiesBuffer>(p) && em.HasComponent<LevelCD>(p))
        {
            var levels = em.GetBuffer<LevelEntitiesBuffer>(p, true); int level = item.variation > 0 ? math.min(LevelScaling.GetMaxLevel(), item.variation) : em.GetComponentData<LevelCD>(p).level;
            if (level >= 0 && level < levels.Length) p = levels[level].entity;
            else return default;
        }
        else return default;
        return p != Entity.Null && em.HasComponent<ExtraInventoryCD>(p) ? em.GetComponentData<ExtraInventoryCD>(p) : default;
    }
    private static string CapacityAfterSwap(World world, Entity player, AIInventoryMove move)
        => CapacityAfterSwapFact(world, player, move)?.Text;
    private static FailureReasonFact? CapacityAfterSwapFact(World world, Entity player, AIInventoryMove move)
    {
        // Only the player side of a swap changes the player capacity providers (bag/pouch gear slots).
        var replacements = new Dictionary<int, ContainedObjectsBuffer>();
        if (move.fromEntity == player) replacements[move.from] = move.beforeTo;
        if (move.toEntity == player) replacements[move.to] = move.beforeFrom;
        return CapacityAfterReplacementFact(world, player, replacements);
    }

    internal static string CapacityAfterRemoval(World world, Entity player, int sourceSlot)
        => CapacityAfterRemovalFact(world, player, sourceSlot)?.Text;
    internal static FailureReasonFact? CapacityAfterRemovalFact(World world, Entity player, int sourceSlot)
        => CapacityAfterReplacementFact(world, player, new Dictionary<int, ContainedObjectsBuffer> { [sourceSlot] = default });

    internal static string CapacityAfterReplacement(World world, Entity player, IReadOnlyDictionary<int, ContainedObjectsBuffer> replacements)
        => CapacityAfterReplacementFact(world, player, replacements)?.Text;
    internal static FailureReasonFact? CapacityAfterReplacementFact(World world, Entity player, IReadOnlyDictionary<int, ContainedObjectsBuffer> replacements)
    {
        var em = world.EntityManager; var inventories = em.GetBuffer<InventoryBuffer>(player, true);
        for (int i = 0; i < inventories.Length; i++)
        {
            var inventory = inventories[i]; int provider = inventory.extraInventorySizeSlot;
            if (provider < 0 || !replacements.TryGetValue(provider, out var replacement)) continue;
            var extra = Extra(world, replacement);
            int end = inventory.startIndex + inventory.sizeX * inventory.sizeY + extra.size;
            bool newTags = inventory.extraInventoryCategoryTagsMask != extra.categoryTagsMask;
            for (int s = inventory.startIndex; s < math.min(inventory.startIndex + inventory.maxSize, em.GetBuffer<ContainedObjectsBuffer>(player, true).Length); s++)
            {
                if (!Read(world, player, s, out var item)) continue;
                if (replacements.TryGetValue(s, out var replaced)) item = replaced;
                if (item.objectID == ObjectID.None) continue;
                if (s >= end) return FailureReasonFact.Fixed("가방/파우치 축소로 물건이 떨어질 슬롯이 있음: " + s, "가방/파우치 축소로 물건이 떨어질 슬롯이 있음: #");
                if (newTags && extra.size < inventory.extraSize) return FailureReasonFact.Fixed("가방/파우치 용량과 태그를 함께 줄이면 게임이 기존 슬롯 물품을 떨어뜨림: " + s, "가방/파우치 용량과 태그를 함께 줄이면 게임이 기존 슬롯 물품을 떨어뜨림: #");
                if (newTags && extra.categoryTagsMask != 0)
                {
                    Entity prefab = Prefab(world, item); ulong tags = prefab != Entity.Null && em.HasComponent<ObjectCategoryTagsCD>(prefab) ? em.GetComponentData<ObjectCategoryTagsCD>(prefab).tagsBitMask : 0;
                    if ((tags & extra.categoryTagsMask) == 0) return FailureReasonFact.Fixed("가방/파우치 변경 후 태그가 맞지 않아 떨어질 물품이 있음: " + s, "가방/파우치 변경 후 태그가 맞지 않아 떨어질 물품이 있음: #");
                }
            }
        }
        return null;
    }
    // 공용생활 M4 (1-8, 커밋 7): of count of item to take out of this chest, what I may take (AIShare.ChestTakeAllowed: a base chest the
    // board knows, others' claims and backed shares left out). On error the requested count is kept.
    internal static int ShareTakeCap(World world, Entity chest, ObjectID item, int count, bool record = true, bool ignoreNoWay = false)
    {
        if (count > 0 && item != ObjectID.None && chest != Entity.Null)
            try
            {
                var em = world.EntityManager; if (!em.Exists(chest) || !em.HasComponent<LocalTransform>(chest)) return count;
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(chest).Position);
                if (record) AIBaseStockReader.ReadOne(world, chest, "take cap");
                int inChest = 0;
                if (em.HasBuffer<InventoryBuffer>(chest)) { var inv = em.GetBuffer<InventoryBuffer>(chest, true); if (inv.Length > 0) for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++) if (Read(world, chest, i, out var x) && x.objectID == item) inChest += Quantity(x); }
                return math.max(0, AIShare.ChestTakeAllowed(item.ToString(), t.x, t.y, inChest, count, out _, record, ignoreNoWay));
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: share take cap failed (as before)", e); }
        return count;
    }
    internal static void Completed(World world, Entity player, AIInventoryMove move, string result, int moved = 1, int2? chestTile = null, string postedRun = "")
    {
        if (move.IsForgeTransfer) return;
        AIMaintenance.NoteInventoryMove(world, player, move);
        // 공용생활 5-4 (R3, 커밋 6): a confirmed store into a chest empties the owed ledger — a goal's store and a goal-less errand (the
        // idle work's deposit) alike; a confirmed take out of a chest uses what was deposited for me there (검수 impl-1 B3)
        if (moved > 0 && move.chest != Entity.Null && (move.IsChestTransfer))
        {
            try { if (move.mode == "store") AIShare.NoteStored(world, move.chest, move.beforeFrom.objectID, moved, move.from, move.beforeFrom.variation); else AIShare.NoteTaken(world, move.chest, move.beforeFrom.objectID, moved, move.salvageTake, move.to); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: share ledger note failed", e); }
            if (move.salvageTake && moved > 0 && move.mode == AIInventoryMove.Take && Read(world, player, move.to, out var salvRecv)) AIMaintenance.RecordUnusedTaken(world, player, move.to, salvRecv, move.salvageGoalRev);
            int2? tile = chestTile ?? (world.EntityManager.Exists(move.chest) && world.EntityManager.HasComponent<LocalTransform>(move.chest) ? AIBody.TileOf(world.EntityManager.GetComponentData<LocalTransform>(move.chest).Position) : (int2?)null);
            if (tile.HasValue) AIExperience.ChestOk(postedRun, move.mode, move.beforeFrom.objectID == ObjectID.None ? "" : move.beforeFrom.objectID.ToString(), tile.Value);
        }
        // impl-5-share-review 8 (검수 impl-2 A1): a confirmed give (an LLM step or the idle give) hands the receiver its own share; a give
        // or drop otherwise only keeps the owed ledger no higher than the bag
        if (moved > 0 && move.IsFloorMove)
        {
            try { AIShare.NoteGaveAway(world, player, move.beforeFrom.objectID, moved, move.mode == "give" ? move.recipientName : ""); } catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: share give note failed", e); }
            try { NotifyCoopGiveDelivered(world, move, moved); } catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: coop give note failed", e); }
        }
        if (move.mode == "hold" && Read(world, player, move.to, out var item))
        {
            var h = new Hand { slot = move.to, item = item }; var info = Info(item);
            // 7-실기2분석 B5: a hold in the combat mode (the combat wield) is the combat weapon; a bag-menu hold stays as before.
            // V6 2 (사용자 결정 2026-11-10): only a weapon becomes the chosen weapon and only what mines the chosen pick (the
            // mining weapons LaserDrillTool / LightningGun both); a shield, armor or any other item held is recorded as neither
            string type = info?.objectType.ToString(), id = item.objectID.ToString();
            if (info != null && AIHandCapabilities.Mines(type, id)) S.mining = h;
            if (info != null && AIHandCapabilities.IsWeapon(type)) { if (S.combatOn) S.combatWeapon = h; else S.weapon = h; }
        }
        if (move.goal != null && ReferenceEquals(move.goal, AIGoals.Goal) && ReferenceEquals(S.goal, move.goal))
        {
            bool transfer = move.IsChestTransfer || move.IsFloorMove;
            if (transfer && move.mode != "drop") S.movedOther += math.max(0, moved);
            S.done = !transfer || move.goal.count > 0 && S.moved >= move.goal.count || move.mode == "store" && move.goal.count <= 0 && StoreRemaining(world, player, move.goal) == 0;
            S.result = result + (transfer && move.mode != "drop" ? $" · 이 목표의 확인된 이동 {S.moved}/{(move.goal.count > 0 ? move.goal.count.ToString() : "대상 전량(남길 수량 제외)")}" : "");
        }
    }
    // wall (가방상자 실기결함 1): false for a big root or an object — a chosen beam weapon does not serve it (its ray passes
    // over them, AIHandCapabilities.MinesTarget); the record stays for walls and the default rule picks a pick.
    // 안 쓰는 물건 정리 X5 (design 2-7, 검수 A5): the chosen hands' slots as recorded — no check, nothing forgotten (TryChosenHand forgets a stale
    // record); the gear facts only guard them (-1 none). Called only while chest sorting is active
    internal static void ChosenSlots(out int mining, out int weapon) { mining = S.mining?.slot ?? -1; weapon = WeaponHand()?.slot ?? -1; }
    public static bool TryChosenHand(World world, Entity player, bool forMining, out int slot, out string what, out string why, bool wall = true)
    {
        slot = -1; what = ""; why = ""; var h = forMining ? S.mining : WeaponHand(); if (h == null) return false;
        what = h.item.objectID.ToString();
        // A moved, broken or unsuitable hand item loses its binding.
        var info = Read(world, player, h.slot, out var item) ? Info(item) : null;
        if (!Read(world, player, h.slot, out item) || !IsMain(world, player, h.slot) || h.slot >= 10 || !Identity(item, h.item)) why = "AI가 고른 손 장비의 슬롯/물품이 바뀜";
        else if (PlayerController.ItemIsBroken(item.objectData)) why = "AI가 고른 손 장비가 고장 남";
        else if (info == null || (forMining ? !AIHandCapabilities.Mines(info.objectType.ToString(), item.objectID.ToString()) : !AIHandCapabilities.IsWeapon(info.objectType.ToString()))) why = "AI가 고른 손 물품은 현재 작업의 도구/무기가 아님";
        if (why != "")
        {
            if (forMining) { if (ReferenceEquals(S.mining, h)) S.mining = null; }
            else if (ReferenceEquals(h, S.combatWeapon)) S.combatWeapon = null; else if (ReferenceEquals(h, S.weapon)) S.weapon = null;
            return false;
        }
        // 가방상자 실기결함 1: a valid chosen beam weapon, asked for a root / object: not this hand (kept for walls)
        if (forMining && !wall && !AIHandCapabilities.MinesTarget(info.objectType.ToString(), item.objectID.ToString(), false)) { why = AIHandCapabilities.BeamNotForTarget(what); return false; }
        slot = h.slot; return true;
    }
    // the worn slots as values (the words: AIReportStock.WornText)
    public static List<StockWornSlotFact> WornFacts(World world, Entity player)
    {
        var l = new List<StockWornSlotFact>(); foreach (var s in GearSlots(world, player)) if (Read(world, player, s.slot, out var item) && item.objectID != ObjectID.None) l.Add(AIGearState.WornSlot(s.name, s.slot, item, Quantity(item)));
        return l;
    }
    public static string WornText(World world, Entity player) => AIReportStock.WornText(WornFacts(world, player));
    // the equipment line after the worn slots, in words: the active preset, the pouches, the bag gate, a give goal's receipt, the
    // inventory skill's last check
    public static string EquipmentTail(World world, Entity player)
    {
        string receipt = ReferenceEquals(S.goal, AIGoals.Goal) && S.goal?.kind == GoalKind.Give
            ? $". 현재 전달 목표 '{S.goal.Text}'의 확인된 수령 {S.moved}/{S.goal.count}, 완료 관측 {(S.done ? "있음" : "없음")}" : "";
        int presets = AIInventoryBulk.PresetCount(world, player); var pouches = Pouches(world, player); int pouchItems = 0, pouchSlots = 0;
        foreach (var pouch in pouches) for (int i = pouch.start; i < pouch.end; i++) { pouchSlots++; if (Read(world, player, i, out var x) && x.objectID != ObjectID.None) pouchItems++; }
        string extra = (presets > 1 ? $". 착용 프리셋 {AIInventoryBulk.ActivePreset(world, player) + 1}/{presets}" : "") + (pouches.Count > 0 ? $". 파우치 칸 {pouchSlots}개 중 물품 {pouchItems}칸" : "");
        return extra + ". " + (Gate(world, player) ?? "가방 조작 가능") + receipt + (ReferenceEquals(S.goal, AIGoals.Goal) && !string.IsNullOrEmpty(S.result) ? ". 최근 확인: " + S.result : "");
    }
    public static string ReportJson(World world, Entity player)
    {
        var inv = new StockInventoryFacts { Worn = WornFacts(world, player), EquipmentTail = EquipmentTail(world, player) };
        for (int i = MainStart(world, player); i < MainEnd(world, player); i++)
            if (Read(world, player, i, out var a) && a.objectID != ObjectID.None)
                inv.BagSlots.Add(AIGearState.BagSlot(i, a, Quantity(a)));
        var all = AIBase.KnownChests();
        var areas = AIChestAreas.Split(all, ChestTile, null);
        if (areas == null) foreach (var c in all) inv.ChestIds.Add(new StockChestIdRow { Id = $"chest:{c.tile.x},{c.tile.y}", Kind = StockChestIdKind.Chest, ObjectId = c.id.ToString(), Opened = c.openedUnix != 0 });
        else foreach (var a in areas) inv.ChestIds.Add(new StockChestIdRow { Id = a.id, Kind = StockChestIdKind.Area, AreaCount = a.items.Count });
        var at = AIBody.Pos(world, player).xz;
        foreach (var b in AIBase.WorldBases()) inv.ChestIds.Add(new StockChestIdRow { Id = AIBasePick.Of(b.id, b.x, b.y), Kind = StockChestIdKind.Base, Main = b.main, X = b.x, Y = b.y, Dist = (int)math.round(math.distance(at, new float2(b.x, b.y))) });
        return AIReportStock.InventoryActionsJson(new ReportStockFacts { Inventory = inv, ChestIds = inv.ChestIds }, AIReportStock.Esc);
    }
}

public sealed partial class InventorySkill : AISkill, ILifeResult
{
    public int ConfirmedWork { get; private set; }
    public int ConfirmedReceived { get; private set; }
    public int RequestedWork => _move?.count ?? 0;
    public string ResultStage { get; private set; } = "미실행";
    public override bool SuppressFailureReport => _move != null && _move.silentFailure || _drop?.Unconfirmed == true;
    // Chest errand facts preserved past completion/cancel (mode, goal kind, failure kind/unseen, sort request/timeout).
    public string ErrandMode => _move != null && AIInventory.Errand(_move.mode) ? _move.mode : "";
    public ObjectID ErrandItem => _move != null && AIInventory.Errand(_move.mode) ? _move.errandItem : ObjectID.None;
    public int ErrandRemaining => _move != null && AIInventory.Errand(_move.mode) ? Math.Max(0, _move.count - _errandMoved) : 0;
    public GoalKind MoveGoalKind => _move?.goal?.kind ?? GoalKind.None;
    public ErrandFailKind ErrandFail { get; private set; }
    public bool ErrandUnseen { get; private set; }
    public bool SortRequested { get; private set; }
    public bool SortTimedOut { get; private set; }
    public bool DirectUnconfirmed => SortTimedOut && MoveGoalKind == GoalKind.SortChest;
    internal bool BulkSent => _sent && _move != null && AIInventoryBulk.Owns(_move.mode); internal bool BulkTimedOut { get; private set; }
    internal void RebindErrandGoal(AIGoal g) { if (_move == null || !AIInventory.Errand(_move.mode)) return; _move.goal = g; if (_errandGoal != null) _errandGoal = g; }
    private readonly AIInventoryMove _move;
    private readonly InventorySwapProgress _exchange;
    private bool _sent, _swapped;
    private float _sentAt;
    private string _postedRun = "";
    private readonly AIWalkStep _walk = new AIWalkStep();
    private HashSet<Entity> _floorBefore;
    private Entity _floor;
    private ContainedObjectsBuffer _floorInitial;
    private bool _sawRecipient;
    private bool _pickupReceipt;
    private int _recipientBefore = -1;
    private int _bagBefore = -1;   // 검수 G1-a: the giver's bag count of the item when the drop was sent (what came back is read against it)
    private float3 _dropPosition;
    private InventoryDeliveryObservationSystem _deliveryObserver;
    private InventoryDeliverySourceObservationSystem _sourceObserver;
    private Entity _sender;
    private string _deliveryObservation = "";
    private string _deliveryObservationShape = "";
    private const float SortTimeoutSeconds = 8f;
    private const float AutoBagSortTimeoutSeconds = 1f;
    private readonly bool _tidyRestore, _autoBagSort;
    private InventoryDropProgress _drop;
    private string _pickupTarget;
    private bool _ambiguousFloor;
    private bool _otherRecipient;
    public InventorySkill(AIInventoryMove move, bool tidyRestore = false, bool autoBagSort = false)
    {
        _autoBagSort = autoBagSort && move?.mode == "sort_bag";
        _move = move; _tidyRestore = tidyRestore; _exchange = move == null ? null : new InventorySwapProgress(AIInventory.Stamp(move.beforeFrom), AIInventory.Stamp(move.beforeTo));
        Name = "가방 조작";
        string rawKey = move?.key ?? "inventory:missing";
        SetWorkKey(rawKey, move != null && !string.IsNullOrEmpty(move.normalizedKey) ? FailureWorkKeyFact.Named(rawKey, move.normalizedKey) : FailureWorkKeyFact.Plain(rawKey));
    }
    public override bool Start(World world, Entity player, float now)
    {
        var stale = AIInventory.StaleFact(world, player, _move, out var kind);
        if (stale.HasValue)
        {
            ErrandFail = kind;
            Status = SkillStatus.Failed; SetFailure(stale.Value); return false;
        }
        if (AIInventory.Errand(_move.mode) && !_move.silentFailure) _errandGoal = AIGoals.Goal;
        if (_move.mode == "inspect" || _move.IsAmountMove || _move.IsFloorMove || AIInventoryBulk.Owns(_move.mode) || AIInventory.Errand(_move.mode)) { Facts.Add(_move.label); return true; }
        if (!AIInventory.Read(world, _move.fromEntity, _move.from, out var from) || !AIInventory.Read(world, _move.toEntity, _move.to, out var to) || !_exchange.MayRequest(AIInventory.Stamp(from), AIInventory.Stamp(to))) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed("교환할 슬롯 상태가 이미 바뀜")); return false; }
        Facts.Add(_move.label); return true;
    }
    public override BodyInput Tick(World world, Entity player, float now)
    {
        _pressSlot = -1;
        if (!_sent && _move.mode == "take" && _move.goal?.kind == GoalKind.Take && !AIInventory.CurrentTake(world, player, _move, _move.goal))
            return Finish(SkillStatus.Cancelled, "꺼내기 목표가 바뀌어 전송 중단");
        if (_move.mode == "inspect") return InspectTick(world, player, now);
        if (AIInventory.Errand(_move.mode)) return ErrandTick(world, player, now);
        if (AIInventoryBulk.Owns(_move.mode)) return BulkTick(world, player, now);
        if (_move.IsAmountMove) return TransferTick(world, player, now);
        if (_move.IsFloorMove) return DropTick(world, player, now);
        if (!_sent)
        {
            var stale = AIInventory.StaleFact(world, player, _move, out var kind);
            if (stale.HasValue) { ErrandFail = kind; return Finish(SkillStatus.Failed, stale.Value); }
            _sent = true; _sentAt = now;
            if (_move.IsChestTransfer) _postedRun = AIExperience.CurrentOpenRunId();
            if (_move.from != _move.to || _move.fromEntity != _move.toEntity)
            {
                var swap = Create.Swap(_move.fromEntity, _move.toEntity, _move.from, _move.to);
                if (!(DirectUse ? QueueObservedOrFallback(world, player, swap, out _postedTick) : AICraft.QueueInventoryChange(world, player, swap))) return Finish(SkillStatus.Failed, "교환 요청 큐에 넣지 못함");
                Facts.Add($"Swap queued {_move.fromEntity}:{_move.from}↔{_move.toEntity}:{_move.to}; completion awaits both slots");
            }
            _exchange.RequestedOnce();
        }
        if (!_swapped && AIInventory.Read(world, _move.fromEntity, _move.from, out var a) && AIInventory.Read(world, _move.toEntity, _move.to, out var b) && _exchange.Observe(AIInventory.Stamp(a), AIInventory.Stamp(b)))
        {
            _swapped = true;
            if (DirectUse) NoteUseSwap(world, player);
        }
        if (_swapped)
        {
            if (_useRestore) return UseRestoreTick(world, player, now);
            if (!AIInventory.ActiveSlotsMatch(world, player, _move)) return Finish(SkillStatus.Failed, "양 슬롯 교환은 관측했지만 활성 장비 프리셋이 바뀌어 현재 착용 완료로 처리하지 않음");
            if (_move.mode == "use") return DirectUse ? DirectUseTick(world, player, now) : UseTick(world, player, now);
            if (_move.IsChestTransfer)
            {
                ConfirmedWork = 1; ConfirmedReceived = _move.mode == "take" ? 1 : 0; ResultStage = _move.mode == "take" ? "가방·파우치 수령 확인(칸 전체)" : "상자 보관 확인(칸 전체)";
                var opened = AIBase.NoteOpened(world, _move.chest); AIInventory.Opened(_move.chest);
                string whole = $"{_move.mode} 칸 전체 교환 관측: {_move.label}"; AIInventory.Completed(world, player, _move, whole, 1, opened?.tile, _postedRun); return Finish(SkillStatus.Done, whole);
            }
            if (_move.mode == "hold")
            {
                if (!AIInventory.Read(world, player, _move.to, out var item) || !AIInventory.Identity(item, _move.beforeFrom)) return Finish(SkillStatus.Failed, "들기로 한 물품이 바뀜");
                var em = world.EntityManager;
                if (em.HasComponent<EquippedObjectCD>(player))
                {
                    var held = em.GetComponentData<EquippedObjectCD>(player);
                    if (held.equippedSlotIndex == _move.to && AIInventory.Identity(held.containedObject, item))
                    {
                        string result = $"AI 선택 손 장비 관측: {_move.to} {AIInventory.Text(item)}"; AIInventory.Completed(world, player, _move, result); return Finish(SkillStatus.Done, result);
                    }
                }
                if (now - _sentAt > 3f) ObserveOnce("inventory-hand-pending", "핫바 이동 후 실제 손 장비를 아직 확인하지 못함");
                return new BodyInput { slot = _move.to };
            }
            string done = $"양 슬롯 교환 관측: {_move.label}"; AIInventory.Completed(world, player, _move, done); return Finish(SkillStatus.Done, done);
        }
        if (DirectUse && now - _sentAt > 3f) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(UseSwapUnseen, UseSwapUnseenShape));
        if (now - _sentAt > 3f) ObserveOnce("inventory-swap-pending", "교환 요청 후 양 슬롯 변화를 아직 확인하지 못함");
        return TidyRestoreTimeout(now, "교환");
    }
    private BodyInput TidyRestoreTimeout(float now, string what) => _tidyRestore && now - _sentAt > SortTimeoutSeconds ? Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"핫바 복구 {what} 요청 후 {SortTimeoutSeconds:F0}초 동안 변화를 확인하지 못함(복구 미확인; 재요청 없음)", $"핫바 복구 {what} 요청 후 #초 동안 변화를 확인하지 못함(복구 미확인; 재요청 없음)")) : BodyInput.Idle;
    // 2026-11-08 빈 선택지 B4: the chosen item is in the chosen hotbar slot; hold it and use it like a player
    // (secondary held for eat / cast, one primary press for an instrument note). Success = the item count went down.
    private float _useStart = -1f, _scanDoneAt = -1f;
    private int _useBefore = -1, _scanDoneCount = -1;
    private BodyInput FinishScanSettle(World world, Entity player, float now, bool direct) { if (now - _scanDoneAt < 0.2f) return new BodyInput { slot = _move.to }; string u = $"{_move.beforeFrom.objectID} 사용 확인: {(direct ? "사용 입력 뒤 " : "")}같은 물품 수량 {_useBefore}→{_scanDoneCount}"; ConfirmedWork = _useBefore - _scanDoneCount; ResultStage = "사용(소비) 확인"; if (!direct) { AIInventory.Completed(world, player, _move, u); return Finish(SkillStatus.Done, u); } return EndUse(world, player, now, SkillStatus.Done, u, markCompleted: true); }
    private BodyInput UseTick(World world, Entity player, float now)
    {
        if (_useStart < 0f) { _useStart = now; _useBefore = AIInventory.MatchingCount(world, player, _move.beforeFrom); Facts.Add($"use start count {_useBefore}"); }
        if (_scanDoneAt >= 0f) return FinishScanSettle(world, player, now, false);
        bool instrument = AIInventory.Info(_move.beforeFrom)?.objectType == ObjectType.Instrument;
        int count = AIInventory.MatchingCount(world, player, _move.beforeFrom);
        if (!instrument && _useBefore >= 0 && count >= 0 && count < _useBefore)
        {
            ConfirmedWork = _useBefore - count;
            if (AIInventory.ScanItem(world, _move.beforeFrom)) { _scanDoneAt = now; _scanDoneCount = count; ResultStage = "사용(소비) 확인; 지도 마커 반영 대기"; return new BodyInput { slot = _move.to }; }
            string used = $"{_move.beforeFrom.objectID} 사용 확인: 같은 물품 수량 {_useBefore}→{count}";
            if (AIInventory.Info(_move.beforeFrom)?.objectType == ObjectType.Eatable)   // 먹은음식-기억: eating through the bag is a meal too
                AIExperience.Ate(world, player, _move.beforeFrom.objectID, _move.beforeFrom.variation, _useBefore - count);
            ResultStage = "사용(소비) 확인"; AIInventory.Completed(world, player, _move, used); return Finish(SkillStatus.Done, used);
        }
        if (instrument && now - _useStart > 0.9f)
        {
            // Review L1: the note itself is not observable here, so nothing is counted as done work and no completion is
            // recorded; the skill only ends after delivering the press, and says the result is unconfirmed.
            string played = $"{_move.beforeFrom.objectID} 연주 입력(주 사용 1회)을 보냄 — 소리·연주 결과는 관측하지 못해 확인된 결과 없음";
            ConfirmedWork = 0; ResultStage = "연주 입력 전송; 결과 미확인"; Facts.Add(played); return Finish(SkillStatus.Done, played);
        }
        if (now - _useStart > 8f)
        {
            // D7 (검수 1 F1 정정): a leash is not consumed — the count cannot show its use; a scanner / summoning idol is
            // consumed when it works, so no decrease in 8 s is a failure (no target, wrong biome, not cast)
            if (AIInventory.CastWithoutConsuming(world, _move.beforeFrom))
            {
                string cast = $"{_move.beforeFrom.objectID} 사용 입력(보조 사용 유지)을 보냄 — 쓰고도 줄지 않는 물품이라 수량으로 결과를 볼 수 없어 확인된 결과 없음";
                ConfirmedWork = 0; ResultStage = "사용 입력 전송; 결과 미확인"; Facts.Add(cast); return Finish(SkillStatus.Done, cast);
            }
            if (AIInventory.ScanItem(world, _move.beforeFrom))
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"사용 입력 8초 동안 {_move.beforeFrom.objectID} 수량 감소 없음 — 탐지기·소환 우상은 성공하면 1개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음", $"사용 입력 #초 동안 {_move.beforeFrom.objectID} 수량 감소 없음 — 탐지기·소환 우상은 성공하면 #개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음"));
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("사용 입력 8초 동안 수량 감소를 관측하지 못함 — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음", "사용 입력 #초 동안 수량 감소를 관측하지 못함 — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음"));
        }
        if (now - _useStart > 4f) ObserveOnce("inventory-use-pending", "사용 입력 후 수량 감소를 아직 확인하지 못함");
        bool press = now - _useStart > 0.4f;
        return new BodyInput { slot = _move.to, secondary = press && !instrument, primary = press && instrument && now - _useStart < 0.6f };
    }

    // A use bound to a use goal (the goal's one row, AIInventory.ScriptUseRow). The hotbar swap is asked once and not seen in
    // 3 s fails; the use counts only an input the body wrote (NoteUseEmitted): its slot held and its button down (an instrument
    // the primary, anything else the secondary). The count read right before the first such input is the base; a decrease seen
    // after it is the use (food: one meal record), seen no earlier than the next tick. An instrument (0.9 s) or a leash (8 s)
    // that sent its input ends Done with no confirmed work (no result is observable); nothing sent ends Failed.
    internal const string UseSwapUnseen = "핫바 교환 요청 후 3초 초과, 양 슬롯 교환 미확인·사용 입력 없음";
    internal const string UseSwapUnseenShape = "핫바 교환 요청 후 #초 초과, 양 슬롯 교환 미확인·사용 입력 없음";
    internal const string UseNotSent = "사용 입력을 보내지 못함";
    public bool DirectUse => _move != null && _move.mode == "use" && _move.goal != null && _move.goal.kind == GoalKind.Use;
    // true once the body wrote this use's input (NoteUseEmitted); kept to the end, a cancel's end too
    public bool UseInputSent { get; private set; }
    private int _pressSlot = -1, _pressCount = -1;
    private bool _pressPrimary;
    private string _swapNote = "", _swapNoteShape = "";
    private void NoteUseSwap(World world, Entity player)
    {
        if (_move.from == _move.to) return;
        string from = AIInventory.SlotName(world, player, _move.from);
        string fromShape = AIInventory.SlotNameShape(world, player, _move.from);
        _swapNote = $"핫바 교환 확인: {AIInventory.Text(_move.beforeFrom)} {from} → 핫바 {_move.to}"
            + (_move.beforeTo.objectID == ObjectID.None ? "(빈 칸)" : $", 밀려난 {AIInventory.Text(_move.beforeTo)} → {from}");
        _swapNoteShape = $"핫바 교환 확인: {AIInventory.TextShape(_move.beforeFrom)} {fromShape} → 핫바 #"
            + (_move.beforeTo.objectID == ObjectID.None ? "(빈 칸)" : $", 밀려난 {AIInventory.TextShape(_move.beforeTo)} → {fromShape}");
        Facts.Add(_swapNote);
    }
    private BodyInput DirectUseTick(World world, Entity player, float now)
    {
        if (_useStart < 0f) _useStart = now;
        if (_scanDoneAt >= 0f) return FinishScanSettle(world, player, now, true);
        var info = AIInventory.Info(_move.beforeFrom);
        bool instrument = info?.objectType == ObjectType.Instrument;
        bool cast = !instrument && AIInventory.CastWithoutConsuming(world, _move.beforeFrom);
        string item = _move.beforeFrom.objectID.ToString();
        int count = AIInventory.MatchingCount(world, player, _move.beforeFrom);
        bool held = AIInventory.Read(world, player, _move.to, out var there);
        bool target = held && AIInventory.Identity(there, _move.beforeFrom);
        float t = now - _useStart;
        if (UseInputSent && !instrument && !cast && count >= 0 && count < _useBefore)
        {
            ConfirmedWork = _useBefore - count;
            if (AIInventory.ScanItem(world, _move.beforeFrom)) { _scanDoneAt = now; _scanDoneCount = count; ResultStage = "사용(소비) 확인; 지도 마커 반영 대기"; return new BodyInput { slot = _move.to }; }
            string used = $"{item} 사용 확인: 사용 입력 뒤 같은 물품 수량 {_useBefore}→{count}";
            if (info?.objectType == ObjectType.Eatable)   // 먹은음식-기억: eating through the bag is a meal too
                AIExperience.Ate(world, player, _move.beforeFrom.objectID, _move.beforeFrom.variation, _useBefore - count);
            ResultStage = "사용(소비) 확인"; return EndUse(world, player, now, SkillStatus.Done, used, markCompleted: true);
        }
        if (!UseInputSent && !target) return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 전에 핫바 {_move.to}의 {item}이 사라지거나 바뀜(지금 {(held ? AIInventory.Text(there) : "읽을 수 없음")}) — 사용 입력 없음", $"사용 입력 전에 핫바 #의 {item}이 사라지거나 바뀜(지금 {(held ? AIInventory.TextShape(there) : "읽을 수 없음")}) — 사용 입력 없음");
        if (t > (instrument ? 0.9f : 8f))
        {
            if (!UseInputSent) return EndUse(world, player, now, SkillStatus.Failed, $"{UseNotSent} — {item}의 {(instrument ? "연주 입력 시간(0.4~0.6초)" : "8초")} 안에 실제 사용 입력이 나가지 않음", $"{UseNotSent} — {item}의 {(instrument ? "연주 입력 시간(#~#초)" : "#초")} 안에 실제 사용 입력이 나가지 않음");
            string unknown = instrument ? $"{item} 연주 입력(주 사용)을 보냄 — 소리·연주 결과는 관측하지 못해 확인된 결과 없음"
                : cast ? $"{item} 사용 입력(보조 사용 유지)을 보냄 — 쓰고도 줄지 않는 물품이라 수량으로 결과를 볼 수 없어 확인된 결과 없음"
                : count < 0 ? $"{item} 사용 입력을 보냈으나 8초까지 같은 물품 수량을 읽지 못해 결과를 확인하지 못함" : null;
            if (unknown != null) { ConfirmedWork = 0; ResultStage = "사용 입력 전송; 결과 미확인"; Facts.Add(unknown); return EndUse(world, player, now, SkillStatus.Done, unknown); }
            if (AIInventory.ScanItem(world, _move.beforeFrom)) return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 뒤 8초 동안 {item} 수량 감소 없음 — 탐지기·소환 우상은 성공하면 1개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음", $"사용 입력 뒤 #초 동안 {item} 수량 감소 없음 — 탐지기·소환 우상은 성공하면 #개 소모; 찾을 대상이 없거나, 맞는 바이옴이 아니거나, 시전되지 않았을 수 있음");
            return EndUse(world, player, now, SkillStatus.Failed, $"사용 입력 뒤 8초 동안 수량 감소를 관측하지 못함({item} {_useBefore}→{count}) — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음", $"사용 입력 뒤 #초 동안 수량 감소를 관측하지 못함({item} #→#) — 재사용 대기, 지금 쓸 수 없는 상태일 수 있음");
        }
        if (t > 4f)
        {
            if (!UseInputSent) ObserveOnce("inventory-use-unsent", "사용 입력을 아직 보내지 못함");
            else if (!cast) ObserveOnce("inventory-use-sent-pending", "사용 입력 후 수량 감소를 아직 확인하지 못함");
        }
        // the input: an instrument's primary only inside 0.4..0.6 s, the secondary held after 0.4 s; never with the item gone
        // from the slot, nor before a consumed item's count is read
        bool press = target && (instrument ? t > 0.4f && t < 0.6f : t > 0.4f) && (instrument || cast || UseInputSent || count > 0);
        if (press) { _pressSlot = _move.to; _pressPrimary = instrument; _pressCount = count; }
        return new BodyInput { slot = _move.to, primary = press && instrument, secondary = press && !instrument };
    }
    // AIBody.NoteEmittedPrimary, with the input it wrote for a server tick: the use's first input that held the asked slot with
    // its button down fixes the base count read right before it
    internal void NoteUseEmitted(int equippedSlot, bool interactHeld, bool secondHeld)
    {
        if (UseInputSent || Status != SkillStatus.Running || _pressSlot < 0 || equippedSlot != _pressSlot || !(_pressPrimary ? interactHeld : secondHeld)) return;
        UseInputSent = true; _useBefore = _pressCount; ResultStage = "사용 입력 전송; 결과 미확인";
        Facts.Add($"사용 입력 보냄: 핫바 {_pressSlot} {(_pressPrimary ? "주 사용" : "보조 사용")}, 입력 직전 같은 물품 수량 {_pressCount}");
    }

    // 2026-11-08 빈 선택지 B2·B3: one game request over a whole inventory (sort / quick stack) or a preset switch.
    private Dictionary<Entity, ContainedObjectsBuffer[]> _bulkBefore;
    private BodyInput BulkTick(World world, Entity player, float now)
    {
        if (_move.mode == "preset")
        {
            if (!_sent) { var stale = AIInventory.StaleFact(world, player, _move); if (stale.HasValue) return Finish(SkillStatus.Failed, stale.Value); _sent = true; _sentAt = now; ResultStage = "프리셋 전환 입력 중"; }
            int active = AIInventoryBulk.ActivePreset(world, player);
            if (active == _move.preset)
            {
                string done = $"착용 프리셋 {active + 1} 활성 관측 — {AIInventoryBulk.PresetText(world, player, active)}";
                ResultStage = "프리셋 전환 확인"; AIInventory.Completed(world, player, _move, done); return Finish(SkillStatus.Done, done);
            }
            if (now - _sentAt > 8f) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"프리셋 {_move.preset + 1} 전환 입력 8초 동안 활성 프리셋 변화 없음(현재 {active + 1})", "프리셋 # 전환 입력 #초 동안 활성 프리셋 변화 없음(현재 #)"));
            if (now - _sentAt > 3f) ObserveOnce("inventory-preset-pending", "프리셋 전환 입력 후 활성 프리셋 변화를 아직 확인하지 못함");
            return new BodyInput { slot = -1, presetAsk = _move.preset + 1 };
        }
        if (!_sent)
        {
            var stale = AIInventory.StaleFact(world, player, _move); if (stale.HasValue) return Finish(SkillStatus.Failed, stale.Value);
            _bulkBefore = AIInventoryBulk.Snapshot(world, player, _move);
            if (!(_autoBagSort ? QueueObservedOrFallback(world, player, Create.Sort(player, true), out _postedTick) : AIInventoryBulk.Queue(world, player, _move))) return Finish(SkillStatus.Failed, "정리 요청 큐에 넣지 못함");
            _sent = true; _sentAt = now; ResultStage = "정상 정리 요청; 칸 변화 미확인";
            Facts.Add($"{_move.mode} queued once; completion awaits observed slot changes");
        }
        string changed = AIInventoryBulk.Diff(world, player, _move, _bulkBefore, out int moved);
        if (changed != null)
        {
            ConfirmedWork = moved; ResultStage = "칸 변화 확인";
            if (_move.chest != Entity.Null) { AIBase.NoteOpened(world, _move.chest); }
            AIInventory.Completed(world, player, _move, changed, moved); return Finish(SkillStatus.Done, changed);
        }
        if (TryAutoBagSortNoChange(world, player, now) is BodyInput autoDone) return autoDone;
        if (_autoBagSort && now - _sentAt >= AutoBagSortTimeoutSeconds)
        {
            BulkTimedOut = true;
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"자동 가방 정렬 요청 후 {(int)AutoBagSortTimeoutSeconds}초 동안 정렬만의 칸 변화 미확인(재요청 없음)", "자동 가방 정렬 요청 후 #초 동안 정렬만의 칸 변화 미확인(재요청 없음)"));
        }
        if (now - _sentAt > SortTimeoutSeconds) { BulkTimedOut = true; return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("정리 요청 후 8초 동안 정리 결과를 확인하지 못함 — 이미 정렬됐거나 옮길 같은 물품·빈 자리가 없었을 수 있음, 또는 줍기 등 다른 칸 변화가 섞여 정렬만의 결과를 가려내지 못함(재요청 없음)", "정리 요청 후 #초 동안 정리 결과를 확인하지 못함 — 이미 정렬됐거나 옮길 같은 물품·빈 자리가 없었을 수 있음, 또는 줍기 등 다른 칸 변화가 섞여 정렬만의 결과를 가려내지 못함(재요청 없음)")); }
        if (now - _sentAt > 3f) ObserveOnce("inventory-bulk-pending", "정리 요청 후 칸 변화를 아직 확인하지 못함");
        return BodyInput.Idle;
    }
    private BodyInput? Navigate(World world, Entity player, Entity target, float reach, float now)
    {
        var em = world.EntityManager;
        if (!em.Exists(target) || !em.HasComponent<LocalTransform>(target)) return Finish(SkillStatus.Failed, "다가갈 대상이 사라짐");
        var position = em.GetComponentData<LocalTransform>(target).Position;
        bool reached = math.distance(AIBody.Pos(world, player).xz, position.xz) <= reach;
        if (EnsureWalkTarget(world, player, position, reach, reached, now)) return null;
        var state = _walk.Step(world, player, now, out var walkIn, arriveNow: reached, holdSlot: -1);
        if (state == WalkStatus.Failed) return FinishWalkFail(_walk, "대상에게 가지 못함: ");
        if (state == WalkStatus.Arrived) { _walk.Stop(); return reached ? (BodyInput?)null : walkIn; }
        return walkIn;
    }
    // 상자 심부름: go to the remembered chest, open it, compare with the memory, move one slot at a time, close it.
    // A memory that no longer matches (fewer items, no room) is told as the fact and the AI chooses again — the code never
    // moves on to another chest (사용자 결정 2026-11-10 4).
    private string _errandPhase = "go";
    private TunnelSkill _errandWalk;
    private Entity _errandBox;
    private InventorySkill _errandSub;
    private int _errandMoved, _errandLeft;
    private string ErrandWhat => _move.mode == "errand_take" ? "꺼내기" : _move.mode == "errand_store" ? "넣기" : _move.mode == "errand_look" ? "내용 보기" : _move.mode == "errand_sort" ? "정렬" : _move.mode == "errand_equip" ? "꺼내 착용" : _move.mode == "errand_hold" ? "꺼내 손에 들기" : "같은 종류 빠른 쌓기";   // 검수 2 N-F1
    // record: false leaves a failed end out of the chest's failed-errand record (an end whose result is unknown)
    private BodyInput ErrandEnd(World world, SkillStatus status, string reason, ErrandFailKind kind = ErrandFailKind.Other, SkillEnd? end = null, bool unseen = false, bool record = true)
    {
        if (_errandSub != null) { _errandSub.Cleanup(world); _errandSub = null; }
        if (_errandWalk != null) { _errandWalk.Cleanup(world); _errandWalk = null; }
        AIInventory.CloseChest();
        if (status == SkillStatus.Failed) { ErrandFail = kind; ErrandUnseen = kind == ErrandFailKind.WalkBlocked && unseen; }
        // Records failed errand metadata bound to its goal, chest tile, errand key, and structured unseen-terrain flag.
        if (_move == null || !_move.silentFailure)
            if (record && status == SkillStatus.Failed && _move != null) AIBase.ErrandEnded(_move.errandTile, reason, _errandGoal, true, kind, Key ?? _move.key ?? "", unseen, _move.mode, _move.errandItem);
        if (end.HasValue) End = end.Value;
        return Finish(status, reason);
    }
    private BodyInput ErrandEndFact(World world, SkillStatus status, FailureReasonFact failure, ErrandFailKind kind = ErrandFailKind.Other, SkillEnd? end = null, bool unseen = false)
    {
        if (_errandSub != null) { _errandSub.Cleanup(world); _errandSub = null; }
        if (_errandWalk != null) { _errandWalk.Cleanup(world); _errandWalk = null; }
        AIInventory.CloseChest();
        if (status == SkillStatus.Failed) { ErrandFail = kind; ErrandUnseen = kind == ErrandFailKind.WalkBlocked && unseen; }
        if (_move == null || !_move.silentFailure)
            if (status == SkillStatus.Failed && _move != null) AIBase.ErrandEnded(_move.errandTile, failure.Text, _errandGoal, true, kind, Key ?? _move.key ?? "", unseen, _move.mode, _move.errandItem);
        if (end.HasValue) End = end.Value;
        return Finish(status, failure);
    }
    private AIGoal _errandGoal;   // the goal the errand started under
    private BodyInput ErrandWalkFailed(World world, Entity player, string where, WalkFailWords walk, SkillEnd end, WalkStop walkStop, WalkStopFacts stopFacts, bool unseen)
    {
        Stop = walkStop; StopFacts = stopFacts;
        AIPlayerSpikeMod.Log($"ERRAND-WALK-FAILED where={where} unseen={(unseen ? 1 : 0)} end={end} stop={walkStop} reason='{walk?.Reason}'");
        return ErrandEnd(world, SkillStatus.Failed, NoteWalk(walk), ErrandFailKind.WalkBlocked, end, unseen);
    }
    private BodyInput ErrandChildFailed(World world, Entity player, string where, AISkill walk, float now)
    {
        if (walk != null && AIWalkStepRules.IsErrandWalkFailure(walk.Walk != null && walk.Walk.Owns(walk.Reason), walk.End, walk.Stop))
        {
            bool unseen = AIDestApproachRules.IsErrandWalkUnseenFail(ErrandFailKind.WalkBlocked, walk.FailedUnseen, walk.Walk?.NoWay, false);
            var cf = walk.ResolveFailure();
            return ErrandWalkFailed(world, player, where, WalkFailWords.Carry(walk.Walk, walk.Reason, $"기억한 상자 {where}로 가지 못함: ", "", "기억한 상자 chest:#,#로 가지 못함: ", "", null, null, cf.Shape, cf.ReasonTarget), walk.End, walk.Stop, walk.StopFacts, unseen);
        }
        return ErrandEnd(world, SkillStatus.Failed, Carry(walk, $"기억한 상자 {where}로 가지 못함: ", "", "기억한 상자 chest:#,#로 가지 못함: ", ""), ErrandFailKind.Other, walk?.End == SkillEnd.Down ? SkillEnd.Down : SkillEnd.None);
    }
    internal const float FastChestStandMaxDist = AIBase.ChestReach - 0.35f;
    internal const float FastChestStandTol = 0.30f;

    private BodyInput ErrandOutOfReach(World world, Entity player, string where, string whereShape, float dist)
    {
        string reachWhy = $"기억한 상자 {where} 옆까지 걸었지만 손 닿는 거리({AIBase.ChestReach:0.#}칸) 안에 들지 못함(지금 {dist:0.0}칸)";
        string reachShape = $"기억한 상자 {whereShape} 옆까지 걸었지만 손 닿는 거리(#칸) 안에 들지 못함(지금 #칸)";
        return ErrandWalkFailed(world, player, where, WalkFailWords.Of("", reachWhy, null, null, "", NavFail.None, null, "", reachShape), SkillEnd.None, WalkStop.None, null, unseen: false);
    }

    private BodyInput ErrandTick(World world, Entity player, float now)
    {
        if (TakeErrandReplaced()) return CancelTakeErrand(world, player, now);
        var memory = AIInventory.ErrandMemory(_move);
        string where = $"chest:{_move.errandTile.x},{_move.errandTile.y}";
        const string whereShape = "chest:#,#";
        if (_errandPhase == "go")
        {
            if (memory == null) return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"고른 상자 {where}의 기억이 사라짐(부서졌거나 다른 것으로 바뀜)", $"고른 상자 {whereShape}의 기억이 사라짐(부서졌거나 다른 것으로 바뀜)"), ErrandFailKind.Other);
            var view = AIChestPair.Visible(world, player, memory, own: false);
            bool holdsDoor = _errandWalk?.HoldsDoor == true;
            if (view != null && !holdsDoor && AIInventoryRules.ErrandOpenNow(view.dist, AIBase.ChestReach, _errandWalk?.FillPending == true))
            {
                if (_errandWalk != null) { _errandWalk.Cleanup(world); _errandWalk = null; }
                _errandBox = view.entity;
                _errandPhase = "open";
            }
            else
            {
                // Walks through walls/objects use planned TunnelSkill; an open visible chest uses TunnelSkill.FastWalk to an open stand within ChestReach.
                bool arrived = false;
                if (_errandWalk == null)
                {
                    var stands = AIInventory.ChestStands(world, player, memory, out bool wallStand);
                    var plan = AIApproach.FirstCachedWithUnseen(world, player, stands, out int2 stand, out string why, out bool planUnseen);
                    if (plan == null)
                    {
                        bool noStandUnseen = stands.Count == 0 && AIInventory.HasUnseenCardinalNeighbor(world, player, memory.tile);
                        bool unseen = AIDestApproachRules.IsErrandWalkUnseenFail(ErrandFailKind.WalkBlocked, planUnseen, null, noStandUnseen);
                        TryNoteChestToolSeal(world, player, memory, stands, unseen, why);
                        return ErrandWalkFailed(world, player, where, WalkFailWords.Of("", $"기억한 상자 {where}로 가는 아는 길 없음: {why}", null, null, "", NavFail.None, null, "", $"기억한 상자 {whereShape}로 가는 아는 길 없음: {why}"), SkillEnd.None, WalkStop.None, null, unseen);
                    }
                    bool openStand = !wallStand && plan.Open && AIChestWay.Reaches(plan) && plan.breaks.Count == 0;
                    int2 fastStand = stand;
                    bool useFast = view != null && openStand
                        && (math.distance((float2)stand, view.pos.xz) <= FastChestStandMaxDist
                            || TryPickFastStand(world, player, stands, view.pos, out fastStand));
                    if (useFast)
                    {
                        _errandWalk = TunnelSkill.FastWalk(fastStand, $"상자 {where}", FastChestStandTol, allowBlockedTarget: false, withNavTail: false);
                        if (!_errandWalk.Start(world, player, now))
                        {
                            var doneInput = FinishFastStart(world, player, where, whereShape, view);
                            if (doneInput.HasValue) return doneInput.Value;
                        }
                    }
                    else
                    {
                        _errandWalk = new TunnelSkill(stand, wallStand, false, $"상자 {where}");
                        if (!_errandWalk.Start(world, player, now))
                        {
                            if (_errandWalk.Status != SkillStatus.Done) { var no = _errandWalk; _errandWalk = null; return ErrandChildFailed(world, player, where, no, now); }
                            arrived = true;
                        }
                    }
                }
                if (_errandPhase == "go" && _errandWalk != null && !_errandWalk.IsFastWalk)
                {
                    if (!arrived)
                    {
                        var walkInput = _errandWalk.Tick(world, player, now);
                        if (_errandWalk.Status == SkillStatus.Running) { ResultStage = $"기억한 상자 {where}로 가는 중"; return walkInput; }
                    }
                    var walk = _errandWalk; _errandWalk = null; walk.Cleanup(world);
                    if (walk.Status == SkillStatus.Failed) return ErrandChildFailed(world, player, where, walk, now);
                    view = AIChestPair.Visible(world, player, memory, own: false);
                    if (view == null) { PrepareFailure($"기억한 상자 {whereShape} 옆에 왔지만 손 닿는 곳에 상자가 보이지 않음(부서졌거나 옮겨졌을 수 있음)"); return ErrandEnd(world, SkillStatus.Failed, $"기억한 상자 {where} 옆에 왔지만 손 닿는 곳에 상자가 보이지 않음(부서졌거나 옮겨졌을 수 있음)", ErrandFailKind.Other); }
                    if (view.dist <= AIBase.ChestReach) { _errandBox = view.entity; _errandPhase = "open"; }
                    else
                    {
                        var postStands = AIInventory.ChestStands(world, player, memory, out bool postWall);
                        if (!postWall && TryPickFastStand(world, player, postStands, view.pos, out int2 postStand))
                        {
                            _errandWalk = TunnelSkill.FastWalk(postStand, $"상자 {where}", FastChestStandTol, allowBlockedTarget: false, withNavTail: false);
                            if (!_errandWalk.Start(world, player, now))
                            {
                                var doneInput = FinishFastStart(world, player, where, whereShape, view);
                                if (doneInput.HasValue) return doneInput.Value;
                            }
                        }
                        else
                        {
                            return ErrandOutOfReach(world, player, where, whereShape, math.distance(AIBody.Pos(world, player).xz, view.pos.xz));
                        }
                    }
                }
                if (_errandPhase == "go" && _errandWalk != null && _errandWalk.IsFastWalk)
                {
                    if (view == null && !_errandWalk.HoldsDoor)
                    {
                        _errandWalk.Cleanup(world);
                        _errandWalk = null;
                        ResultStage = $"기억한 상자 {where}가 걷는 중 화면 밖으로 나감 — 아는 길로 감";
                        return BodyInput.Idle;
                    }
                    bool reached = view != null && view.dist <= AIBase.ChestReach;
                    var fastInput = _errandWalk.TickFast(world, player, now, arriveNow: reached);
                    if (_errandWalk.Status == SkillStatus.Running)
                    {
                        ResultStage = view != null ? $"기억한 상자 {where}로 가는 중(보이는 상자까지 {view.dist:0.0}칸)" : $"기억한 상자 {where}로 가는 중";
                        return fastInput;
                    }
                    var fast = _errandWalk; _errandWalk = null; fast.Cleanup(world);
                    if (fast.Status == SkillStatus.Failed)
                    {
                        bool unseen = AIDestApproachRules.IsErrandWalkUnseenFail(ErrandFailKind.WalkBlocked, false, fast.Walk?.NoWay, false);
                        var ff = fast.ResolveFailure();
                        return ErrandWalkFailed(world, player, where, WalkFailWords.Carry(fast.Walk, fast.Reason, $"기억한 상자 {where}로 가지 못함: 보이는 상자까지 걷지 못함: ", "", $"기억한 상자 {whereShape}로 가지 못함: 보이는 상자까지 걷지 못함: ", "", null, null, ff.Shape, ff.ReasonTarget), fast.End, fast.Stop, fast.StopFacts, unseen);
                    }
                    if (view == null)
                    {
                        ResultStage = $"기억한 상자 {where}가 걷는 중 화면 밖으로 나감 — 아는 길로 감";
                        return BodyInput.Idle;
                    }
                    float d = math.distance(AIBody.Pos(world, player).xz, view.pos.xz);
                    if (d > AIBase.ChestReach)
                    {
                        return ErrandOutOfReach(world, player, where, whereShape, d);
                    }
                    _errandBox = view.entity;
                    _errandPhase = "open";
                }
            }
        }
        if (_errandPhase == "open")
        {
            var seen = AIBase.NoteOpened(world, _errandBox);
            if (seen == null || !AIInventory.OwnChest(world, _errandBox)) return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"상자 {where}를 열 수 없음", $"상자 {whereShape}를 열 수 없음"), ErrandFailKind.Other);
            AIInventory.Opened(_errandBox);
            string nowText = AIBase.ChestText(seen, AIBody.Pos(world, player));
            string nowShape = AIBase.ChestShape(seen);
            string chestTarget = $"({seen.tile.x},{seen.tile.y})";
            Facts.Add("열어 본 지금 내용: " + nowText);
            if (_move.mode == "errand_look") { ResultStage = "상자 내용 관측"; return ErrandEnd(world, SkillStatus.Done, $"상자 {where}를 열어 현재 내용 관측: {nowText}", ErrandFailKind.None); }
            if (_move.mode == "errand_take" || _move.mode == "errand_equip" || _move.mode == "errand_hold")
            {
                PrepareFailure($"{AIUnusedMove.SlotGone}: {_move.errandItem} 칸 #(내구 #) — 꺼내지 않음. 지금 상자 {nowShape}", chestTarget);
                if (_move.errandSlot >= 0 && !_move.errandExactSlot && _move.mode == "errand_take" && !ErrandGearSlot(world)) return ErrandEnd(world, SkillStatus.Failed, $"{AIUnusedMove.SlotGone}: {_move.errandItem} 칸 {_move.errandSlot}(내구 {_move.errandDur}) — 꺼내지 않음. 지금 상자 {nowText}", ErrandFailKind.Other);   // X7b: that very slot, else the same three in the chest
                PrepareFailure(null);
                if (_move.salvageTake) { string sv = ErrandSalvageVerify(world); if (sv != null) return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed(sv, reasonTarget: chestTarget), ErrandFailKind.MissingItem); }
                if (!AIInventory.TryErrandCount(world, _errandBox, _move, out int has))
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed("열어 본 상자의 내용을 읽지 못함"));
                if (_move.errandExactSlot && has == 0)
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"지정한 상자 {_move.errandSlot}번 칸에 {_move.errandItem} 없음", "지정한 상자 #번 칸에 물품 없음", reasonTarget: chestTarget), ErrandFailKind.MissingItem);
                if (_move.unconfirmedNamed && has > 0 && has < _move.count) _move.count = has;
                if (has < _move.count)
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"열어 보니 기억과 다름: {_move.errandItem} 기억 {(_move.errandRemembered >= 0 ? _move.errandRemembered + "개" : "모름")} → 지금 {has}개(꺼내려던 {_move.count}개). 꺼내지 않음 — 지금 상자 {nowText}", $"열어 보니 기억과 다름: {_move.errandItem} 기억 {(_move.errandRemembered >= 0 ? "#개" : "모름")} → 지금 #개(꺼내려던 #개). 꺼내지 않음 — 지금 상자 {nowShape}", reasonTarget: chestTarget), ErrandFailKind.MissingItem);
            }
            else if (_move.mode == "errand_store")
            {
                if (!AIInventory.TryChestRoom(world, _errandBox, _move.beforeFrom, out int room))
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed("열어 본 상자의 칸을 읽지 못함"));
                if (room < _move.count)
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"열어 보니 {_move.beforeFrom.objectID} {_move.count}개가 다 들어가지 않음(지금 넣을 수 있는 양 {room}개). 넣지 않음 — 지금 상자 {nowText}", $"열어 보니 {_move.beforeFrom.objectID} #개가 다 들어가지 않음(지금 넣을 수 있는 양 #개). 넣지 않음 — 지금 상자 {nowShape}", reasonTarget: chestTarget), ErrandFailKind.ChestFull);
            }
            else
            {
                string bulkMode = _move.mode == "errand_sort" ? "sort_chest" : "quickstack_chest";
                var bulk = AIInventoryBulk.Moves(world, player, "chest", _errandBox).Find(x => x.mode == bulkMode);
                if (bulk == null) return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed($"열어 보니 {ErrandWhat}할 것이 없음 — 지금 상자 {nowText}", $"열어 보니 {ErrandWhat}할 것이 없음 — 지금 상자 {nowShape}", reasonTarget: chestTarget), ErrandFailKind.Other);
                _errandSub = new InventorySkill(bulk);
                if (!_errandSub.Start(world, player, now)) return ErrandEnd(world, SkillStatus.Failed, Carry(_errandSub, ""), ErrandFailKind.Other);
                _errandPhase = "bulk";
            }
            if (_errandPhase == "open") { _errandLeft = _move.count; _errandPhase = "move"; }
        }
        if (_errandPhase == "bulk")
        {
            var input = _errandSub.Tick(world, player, now);
            if (_move.mode == "errand_sort") { SortRequested = SortRequested || _errandSub.BulkSent; SortTimedOut = _errandSub.BulkTimedOut; }
            if (_errandSub.Status == SkillStatus.Running) { ResultStage = $"상자 {where} {ErrandWhat} 확인 중"; return input; }
            var sub = _errandSub; _errandSub = null; sub.Cleanup(world);
            var status = sub.Status; Facts.AddRange(sub.Facts); ConfirmedWork = sub.ConfirmedWork;
            return ErrandEnd(world, status, status == SkillStatus.Failed ? Carry(sub, $"상자 {where} {ErrandWhat}: ", "", $"상자 {whereShape} {ErrandWhat}: ", "") : $"상자 {where} {ErrandWhat}: {sub.Reason}", status == SkillStatus.Done ? ErrandFailKind.None : ErrandFailKind.Other,
                record: !(status == SkillStatus.Failed && DirectUnconfirmed));
        }
        if (_errandPhase == "move")
        {
            if (_errandSub == null)
            {
                if (GoalTake && _errandGoal.count > 0) _errandLeft = math.min(_errandLeft, AIInventory.MenuRequestedCount(_errandGoal));
                if (_errandLeft <= 0) return _errandMoved > 0 ? ErrandFinish(world, player) : CancelTakeErrand(world, player, now);
                var next = ErrandNextMove(world, player, out var rejected);
                if (next == null && _errandMoved == 0 && rejected != ErrandFailKind.Other)
                {
                    string why = rejected == ErrandFailKind.BagNoRoom ? AIInventory.BagRoomWords
                        : rejected == ErrandFailKind.ChestFull ? "상자에 넣을 공간 부족"
                        : rejected == ErrandFailKind.ShareShort ? "공용: 꺼낼 내 몫 부족"
                        : rejected == ErrandFailKind.NoItem ? "가방에 보관할 물품 없음" : "상자에 꺼낼 품목 없음";
                    return ErrandEndFact(world, SkillStatus.Failed, FailureReasonFact.Fixed(why), rejected);
                }
                if (next == null) return _errandMoved > 0 ? ErrandFinish(world, player) : ErrandEndFact(world, SkillStatus.Failed, _move.mode == "errand_hold"
                    ? FailureReasonFact.Fixed($"상자 {where}를 열었지만 {_move.errandItem}을(를) 넣을 핫바 칸이 없음 — 빈 칸이 없고 남은 칸이 손에 든 물품·장비·도구뿐이라 맞바꾸지 않음", $"상자 {whereShape}를 열었지만 {_move.errandItem}을(를) 넣을 핫바 칸이 없음 — 빈 칸이 없고 남은 칸이 손에 든 물품·장비·도구뿐이라 맞바꾸지 않음")
                    : _move.mode == "errand_equip"
                        ? FailureReasonFact.Fixed($"상자 {where}를 열었지만 {_move.errandItem}을(를) {_move.destination}에 착용할 수 없음(칸·물품 조건)", $"상자 {whereShape}를 열었지만 {_move.errandItem}을(를) {_move.destination}에 착용할 수 없음(칸·물품 조건)")
                        : FailureReasonFact.Fixed($"상자 {where}를 열었지만 옮길 칸을 찾지 못함(옮긴 {_errandMoved}/{_move.count}개)", $"상자 {whereShape}를 열었지만 옮길 칸을 찾지 못함(옮긴 #/#개)"), ErrandFailKind.Other);
                if (GoalTake && !AIInventory.CurrentTake(world, player, next, _errandGoal)) return CancelTakeErrand(world, player, now);
                _errandSub = new InventorySkill(next);
                if (!_errandSub.Start(world, player, now)) { var no = _errandSub; _errandSub = null; return _errandMoved > 0 ? ErrandFinish(world, player) : ErrandEnd(world, SkillStatus.Failed, Carry(no, ""), no.ErrandFail == ErrandFailKind.None ? ErrandFailKind.Other : no.ErrandFail); }
            }
            var input = _errandSub.Tick(world, player, now);
            if (_errandSub.Status == SkillStatus.Running) { ResultStage = $"상자 {where} {ErrandWhat} 중 ({_errandMoved}/{_move.count}개 확인)"; return input; }
            var sub = _errandSub; _errandSub = null; sub.Cleanup(world); Facts.AddRange(sub.Facts);
            if ((_move.mode == "errand_equip" || _move.mode == "errand_hold") && sub.Status == SkillStatus.Done)
            {
                ConfirmedWork = 1; ResultStage = _move.mode == "errand_equip" ? "상자에서 꺼내 착용 확인" : "상자에서 꺼내 손에 듦 확인";
                return ErrandEnd(world, SkillStatus.Done, $"상자 chest:{_move.errandTile.x},{_move.errandTile.y}에서 {_move.errandItem}을(를) 꺼내 {(_move.mode == "errand_equip" ? _move.destination + "에 착용함" : "손에 듦")}: {sub.Reason}", ErrandFailKind.None);
            }
            if (sub.Status == SkillStatus.Failed || sub.ConfirmedWork <= 0)
                return _errandMoved > 0 ? ErrandFinish(world, player) : ErrandEnd(world, SkillStatus.Failed, Carry(sub, $"상자 {where} {ErrandWhat} 실패: ", "", $"상자 {whereShape} {ErrandWhat} 실패: ", ""), sub.ErrandFail == ErrandFailKind.None ? ErrandFailKind.Other : sub.ErrandFail);
            _errandMoved += sub.ConfirmedWork; _errandLeft -= sub.ConfirmedWork;
            return BodyInput.Idle;
        }
        return BodyInput.Idle;
    }
    // The next one-slot move with the exact menu rules (MenuMoves: actual slots, the goal binding, the stale checks).
    static int _errandPickId = -1;
    private AIInventoryMove ErrandNextMove(World world, Entity player, out ErrandFailKind rejected)
    {
        if (_errandPickId < 0) _errandPickId = AIFrameProf.Id("inv.errandpick");
        using (new AIFrameProf.Scope(_errandPickId)) using (AIChestPair.Pick(world, player)) return ErrandNextMoveNow(world, player, out rejected);
    }
    private AIInventoryMove ErrandNextMoveNow(World world, Entity player, out ErrandFailKind rejected)
    {
        rejected = ErrandFailKind.Other;
        bool take = _move.mode == "errand_take";
        var em = world.EntityManager; var inv = em.GetBuffer<InventoryBuffer>(_errandBox, true); if (inv.Length == 0) return null;
        if (_move.mode == "errand_equip" || _move.mode == "errand_hold")
        {
            // F6: the existing chest → gear / hotbar swap (MenuMoves CrossSwap); the hotbar slot by the V6 rule
            for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++)
            {
                if (!AIInventory.Read(world, _errandBox, i, out var x) || x.objectID != _move.errandItem) continue;
                var moves = AIInventory.MenuMoves(world, player, _errandBox, i, _move.mode == "errand_equip" ? "equip" : "hold", _errandBox, Entity.Null, "", 1);
                if (_move.mode == "errand_equip") { var m = moves.Find(y => y.destination == _move.destination); if (m != null) return m; continue; }
                // 검수 2 N-F3: the leaf's rule (AIInventory.ChestHoldSlot) — so the leaf names the slot this errand takes
                int slot = AIInventory.ChestHoldSlot(world, player, _move.errandItem, h => moves.Exists(y => y.to == h));
                if (slot >= 0) return moves.Find(y => y.to == slot);
                // 검수 2 s8: another chest slot of the kind may still move (as the wear above)
            }
            return null;   // only the held item, gear and tools left: no swap (the errand says so)
        }
        var sources = new List<int>();
        if (take) { for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size; i++) if (AIInventory.Read(world, _errandBox, i, out var x) && x.objectID == _move.errandItem && (_move.errandVariation < 0 || x.variation == _move.errandVariation) && (_move.errandSlot < 0 || i - inv[0].startIndex == _move.errandSlot)) sources.Add(i); }
        else sources.Add(_move.from);
        if (take && sources.Count == 0)
        {
            if (AIInventory.TryErrandCount(world, _errandBox, _move, out int n) && n == 0) rejected = ErrandFailKind.MissingItem;
            return null;
        }
        int limit = take ? AIInventory.ShareTakeCap(world, _errandBox, _move.errandItem, _errandLeft, ignoreNoWay: _move.salvageTake) : _errandLeft;
        if (limit <= 0) { rejected = ErrandFailKind.ShareShort; return null; }
        bool fits = false;
        foreach (int slot in sources)
        {
            var source = take ? _errandBox : player;
            if (!AIInventory.Read(world, source, slot, out var item)) continue;
            if (item.objectID != _move.errandItem) { rejected = take ? ErrandFailKind.MissingItem : ErrandFailKind.NoItem; continue; }
            if (take ? !AIInventory.CarriedHasRoomFor(world, player, item) : AIInventory.ChestRoom(world, _errandBox, item) <= 0)
            {
                if (!fits) rejected = take ? ErrandFailKind.BagNoRoom : ErrandFailKind.ChestFull;
                continue;
            }
            fits = true; rejected = ErrandFailKind.Other;
            var targets = AIInventory.MenuMoves(world, player, source, slot, take ? "take" : "store", _errandBox, Entity.Null, "", 1);
            if (_move.salvageTake) { if (ErrandSalvageVerify(world) != null) return null; targets = FilterSalvageTakeTargets(world, player, targets); }
            // 검수 1 S4: the same stack first; 검수 2 s9: the rest keep their order (hotbar → bag → pouch, as the game's quick move)
            var sameFirst = targets.FindAll(x => x.beforeTo.objectID == item.objectID); sameFirst.AddRange(targets.FindAll(x => x.beforeTo.objectID != item.objectID)); targets = sameFirst;
            foreach (var target in targets)
            {
                int n = math.min(limit, math.min(AIInventory.Quantity(item), AIInventory.MenuMaximum(world, player, target)));
                if (n <= 0) continue;
                var exact = AIInventory.MenuMoves(world, player, source, slot, take ? "take" : "store", _errandBox, Entity.Null, "", n).Find(x => x.toEntity == target.toEntity && x.to == target.to);
                if (exact != null) return ApplySalvageTakeMove(exact);
            }
        }
        return null;
    }
    private BodyInput ErrandFinish(World world, Entity player)
    {
        bool take = _move.mode == "errand_take";
        ConfirmedWork = _errandMoved; ConfirmedReceived = take ? _errandMoved : 0;
        ResultStage = take ? "상자에서 꺼내 가방 수령 확인" : "상자 넣기 확인";
        var seen = _errandBox != Entity.Null ? AIBase.NoteOpened(world, _errandBox) : null;
        string after = seen != null ? AIBase.ChestText(seen, AIBody.Pos(world, player)) : "";
        string item = take ? _move.errandItem.ToString() : _move.beforeFrom.objectID.ToString();
        return ErrandEnd(world, SkillStatus.Done, $"상자 chest:{_move.errandTile.x},{_move.errandTile.y}{(take ? "에서" : "에")} {item} {_errandMoved}/{_move.count}개 {(take ? "꺼냄(가방 수령 확인)" : "넣음(상자 증가 확인)")}. 지금 상자 {after}", ErrandFailKind.None);
    }
    private BodyInput InspectTick(World world, Entity player, float now)
    {
        if (!AIInventory.OwnChest(world, _move.chest)) return Finish(SkillStatus.Failed, "살펴볼 상자가 사라지거나 소유가 바뀜");
        var nav = Navigate(world, player, _move.chest, AIBase.ChestReach, now); if (nav.HasValue) return nav.Value;
        var chest = AIBase.NoteOpened(world, _move.chest);
        if (chest == null) return Finish(SkillStatus.Failed, "상자로 열어 볼 수 없음");
        AIInventory.Opened(_move.chest);
        return Finish(SkillStatus.Done, $"상자를 열어 현재 내용 관측: {AIBase.ChestText(chest, AIBody.Pos(world, player))}. 물품 이동은 다음 선택");
    }
    private BodyInput TransferTick(World world, Entity player, float now)
    {
        if (_move.IsForgeTransfer)
        {
            string observation = AIMaintenance.MoveObservationReady(world, player, _move);
            if (observation != null) return Finish(SkillStatus.Failed, observation);
        }
        if (!_sent)
        {
            var stale = AIInventory.StaleFact(world, player, _move, out var kind);
            if (stale.HasValue) { ErrandFail = kind; return Finish(SkillStatus.Failed, stale.Value); }
            var em = world.EntityManager; var inventory = em.GetBuffer<InventoryBuffer>(_move.toEntity, true);
            if (inventory.Length == 0) return Finish(SkillStatus.Failed, "목적 인벤토리 설정 없음");
            int end = _move.toEntity == player ? AIInventory.InventoryEnd(world, player, _move.to) : inventory[0].startIndex + inventory[0].size;
            var change = Create.MoveAmount(_move.fromEntity, _move.from, _move.toEntity, _move.to, end, _move.count, false);
            if (_move.IsForgeTransfer)
            {
                if (!AICraft.QueueInventoryChange(world, player, change, out _postedTick, out string why)) return Finish(SkillStatus.Failed, why);
                AIMaintenance.MovePosted(world, player, _move, _postedTick, change);
            }
            else if (!QueueObservedOrFallback(world, player, change, out _postedTick)) return Finish(SkillStatus.Failed, "물품 이동 요청 큐에 넣지 못함");
            _sent = true; _sentAt = now;
            if (_move.IsChestTransfer) _postedRun = AIExperience.CurrentOpenRunId();
            Facts.Add($"MoveAmount queued {_move.count}; no drop/destroy path; awaits actual source and destination change");
            ResultStage = "정상 이동 요청; 양쪽 변화 미확인";
        }
        int actual = ObservedTransferWithSettle(world, player);
        if (actual > 0)
        {
            if (_move.IsForgeTransfer)
            {
                string pending = AIMaintenance.MoveReceiptReady(world, player, _move);
                if (pending != null) { ObserveOnce("maintenance-transfer-processing", "양쪽 이동 변화 확인; " + pending); ResultStage = "양쪽 이동 변화 확인; 요청 처리 미확인"; return BodyInput.Idle; }
                AIMaintenance.MoveObserved(world, player, _move, actual);
            }
            ConfirmedWork = actual; ConfirmedReceived = _move.ReceivesInBag ? actual : 0;
            ResultStage = _move.ReceivesInBag ? "가방·파우치 수령 확인" : _move.IsForgeTransfer ? "자기 정비 대장간 투입 확인" : _move.mode == AIInventoryMove.Move ? "가방·파우치 안 이동 확인" : "상자 보관 확인";
            int2? chestTile = null;
            if (_move.IsChestTransfer) { chestTile = AIBase.NoteOpened(world, _move.chest)?.tile; AIInventory.Opened(_move.chest); }
            string result = $"{_move.mode} 실제 양쪽 슬롯 변화로 {actual}/{_move.count}개 이동 확인: {_move.from}→{_move.to}";
            AIInventory.Completed(world, player, _move, result, actual, chestTile, _postedRun); return Finish(SkillStatus.Done, result);
        }
        if (now - _sentAt > 3f) ObserveOnce("inventory-transfer-pending", "이동 요청 후 출발 감소와 목적 증가를 같은 수량으로 아직 확인하지 못함");
        if (_move.IsChestTransfer && !_tidyRestore && !_move.IsForgeTransfer && now - _sentAt > SortTimeoutSeconds) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("상자 이동 요청 후 8초 동안 양쪽 슬롯 변화를 확인하지 못함(재요청 없음)", "상자 이동 요청 후 #초 동안 양쪽 슬롯 변화를 확인하지 못함(재요청 없음)"));
        return TidyRestoreTimeout(now, "이동");
    }
    private Dictionary<Entity, ContainedObjectsBuffer> Floor(World world, float3 position)
    {
        var result = new Dictionary<Entity, ContainedObjectsBuffer>(); var em = world.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = q.ToEntityArray(Allocator.Temp))
            foreach (var entity in entities)
            {
                if (math.distance(em.GetComponentData<LocalTransform>(entity).Position.xz, position.xz) > 2.5f || !AIInventory.Read(world, entity, 0, out var item) || item.objectID == ObjectID.None) continue;
                result[entity] = item;
            }
        return result;
    }
    private BodyInput DropTick(World world, Entity player, float now)
    {
        var em = world.EntityManager;
        if (!_sent)
        {
            var stale = AIInventory.StaleFact(world, player, _move); if (stale.HasValue) return FinishGiveStale(stale.Value);
            if (_move.mode == "give")
            {
                // The give step fails after 20 seconds of approach without getting within a tile of the recipient.
                PrepareFailure("수령자 #칸 안으로 #초 안에 닿지 못해 내려놓지 않음(접근 한도)");
                if (AIGiveLimits.Over(AIBrain.CraftScriptGive(_move.goal), false, now - StartTime - GiveSpotSpent(now), 0f) != null) return Finish(SkillStatus.Failed, $"수령자 1칸 안으로 {(int)AIGiveLimits.ApproachSeconds}초 안에 닿지 못해 내려놓지 않음(접근 한도)");   // unusedfix-8 (code-review-8 하-1): the step aside is not the approach
                PrepareFailure(null);
                if (now - StartTime > 30f) ObserveOnce("inventory-recipient-approach", "수령자 접근 30초 경과, 아직 내려놓지 않음");
                var navigation = Navigate(world, player, _move.recipient, 1.0f, now); if (navigation.HasValue) return navigation.Value;
                var targetPosition = em.GetComponentData<LocalTransform>(_move.recipient).Position;
                if (!AIVision.CanSee(AIBody.Pos(world, player), targetPosition.xz)) { PreSendSightLost = true; return Finish(SkillStatus.Failed, "수령자가 현재 보이지 않아 내려놓지 않음"); }
                var aside = GiveSpotTick(world, player, targetPosition, now); if (aside.HasValue) return aside.Value;   // unusedfix-8 결함 A2: no other player in pickup reach of the put-down spot (AIInventory.GiveSpot.cs)
                _recipientBefore = AIInventory.MatchingCount(world, _move.recipient, _move.beforeFrom);
                if (_recipientBefore < 0) return Finish(SkillStatus.Failed, "수령자 가방의 전달 전 수량을 관측할 수 없어 내려놓지 않음");
                try { _bagBefore = AIInventory.Available(world, player, _move.beforeFrom.objectID); } catch { _bagBefore = -1; }
            }
            else
            {
                _bagBefore = AIInventory.MatchingCount(world, player, _move.beforeFrom);
                if (_bagBefore < _move.count) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("내려놓기 전 같은 물품의 전체 수량을 확인하지 못해 전송하지 않음"));
            }
            _dropPosition = AIBody.Pos(world, player);
            _floorBefore = new HashSet<Entity>();
            // Exclude every pre-existing drop identity, including an old sender drop that
            // could move into this area while the queued request is being processed.
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>()))
            using (var existing = query.ToEntityArray(Allocator.Temp))
                foreach (var entity in existing) _floorBefore.Add(entity);
            // A render-frame Tick can run after the server inventory consumer removes the pickup.
            _sender = player;
            _sourceObserver = world.GetOrCreateSystemManaged<InventoryDeliverySourceObservationSystem>();
            var simulation = world.GetOrCreateSystemManaged<Unity.NetCode.PredictedSimulationSystemGroup>();
            simulation.AddSystemToUpdateList(_sourceObserver);
            simulation.SortSystems();
            _sourceObserver.Watch(this);
            _deliveryObserver = world.GetOrCreateSystemManaged<InventoryDeliveryObservationSystem>();
            var group = world.GetOrCreateSystemManaged<InventorySystemGroup>();
            group.AddSystemToUpdateList(_deliveryObserver);
            group.SortSystems();
            _deliveryObserver.Watch(this);
            if (!AICraft.QueueInventoryChange(world, player, Create.DropItem(player, _move.from, _move.count, _dropPosition, player))) return Finish(SkillStatus.Failed, "내려놓기 요청 큐에 넣지 못함");
            _sent = true; _sentAt = now;
            Facts.Add($"DropItem queued at self position, dropper pickup blocked; source {_move.from}, units {_move.count}; recipient inventory never written");
            if (_move.mode == "drop")
            {
                _drop = AIInventory.DropFor(_move.goal) ?? new InventoryDropProgress(_move, _move.count);
                _drop.Sent(_move.count, _bagBefore, now);
                _deliveryObservation = $"내려놓기 {_move.count}개 요청 전송, 같은 물품 전체 {_bagBefore}개에서 감소 확인 중";
                return BodyInput.Idle;
            }
        }
        if (_drop != null)
        {
            if (!_drop.Pending || Status != SkillStatus.Running) return BodyInput.Idle;
            CaptureDelivery(world, true);
            _drop.Observe(AIInventory.MatchingCount(world, player, _move.beforeFrom), now, _floor != Entity.Null, _pickupTarget, _pickupReceipt);
            if (_drop.Pending) return BodyInput.Idle;
            string summary = _drop.Summary();
            ResultStage = summary;
            if (_drop.Unconfirmed) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(summary));
            ConfirmedWork = _move.count;
            AIInventory.Completed(world, player, _move, summary, ConfirmedWork);
            return Finish(SkillStatus.Done, summary);
        }
        int removed = -1, floorRemoved = -1;
        int recipientNow = AIInventory.MatchingCount(world, _move.recipient, _move.beforeFrom);
        int gained = _recipientBefore >= 0 && recipientNow >= 0 ? recipientNow - _recipientBefore : -1;
        if (AIInventory.Read(world, player, _move.from, out var from))
        {
            int left = from.objectID == ObjectID.None ? 0 : AIInventory.Identity(from, _move.beforeFrom) ? AIInventory.Quantity(from) : -1;
            if (left >= 0) removed = AIInventory.Quantity(_move.beforeFrom) - left;
        }
        CaptureDelivery(world);
        if (_ambiguousFloor) return Finish(SkillStatus.Failed, "동시에 같은 바닥 물품이 여러 개 생겨 이번 내려놓기에 귀속하지 못함(재전송 없음)");
        if (_otherRecipient) return Finish(SkillStatus.Failed, AIGiveSpot.OtherTakenWords + "(재전송 없음)" + OtherTakenTail(world, now));   // unusedfix-8 결함 A3: who took it; its spot failed for the retry
        if (_floor != Entity.Null && removed == _move.count)
        {
            if (!em.Exists(_floor)) floorRemoved = AIInventory.Quantity(_floorInitial);
            else if (AIInventory.Read(world, _floor, 0, out var remainingFloor))
            {
                if (remainingFloor.objectID == ObjectID.None) floorRemoved = AIInventory.Quantity(_floorInitial);
                else if (AIInventory.Identity(remainingFloor, _floorInitial) && (AIInventory.Info(_floorInitial)?.isStackable == true || remainingFloor.amount == _floorInitial.amount)) floorRemoved = AIInventory.Quantity(_floorInitial) - AIInventory.Quantity(remainingFloor);
            }
            int received = AIInventoryRules.ObservedDelivery(removed, _move.count, _floor != Entity.Null, _pickupReceipt, floorRemoved, gained);
            if (received > 0)
            {
                string result = $"전달 run{Run}, 목표 {_move.goal?.Text ?? "개별 선택"}, 출발 {_sender} 슬롯 {_move.from} 감소 {removed}/{_move.count}, 바닥 {_floor} 지정 pickup {_pickupReceipt}·소비 {floorRemoved}, {_move.recipientName}({_move.recipient}) 전체 가방·착용 {_recipientBefore}→{recipientNow}, {received}/{_move.count}개 수령 확인";
                ConfirmedWork = ConfirmedReceived = received;
                ResultStage = "지정 수령자 실제 수령 확인";
                AIInventory.Completed(world, player, _move, result, received); return Finish(SkillStatus.Done, result);
            }
        }
        string receiver = recipientNow < 0 ? "미관측" : $"전 {_recipientBefore}, 현재 {recipientNow}, 증가 {gained}";
        string receiverShape = recipientNow < 0 ? "미관측" : "전 #, 현재 #, 증가 #";
        _deliveryObservation = $"내려놓기 요청 1회 전송, 출발 감소 {(removed < 0 ? "미관측" : removed.ToString())}/{_move.count}, 바닥 {_floor} 감소 {(floorRemoved < 0 ? "미관측" : floorRemoved.ToString())}, 수령자 전체 가방·착용 {receiver}, 지정 대상 관측 {_sawRecipient}, 지정 pickup 요청 {_pickupReceipt}. 수령 귀속 미확인, 재전송 없음";
        _deliveryObservationShape = $"내려놓기 요청 #회 전송, 출발 감소 {(removed < 0 ? "미관측" : "#")}/#, 바닥 Entity(#:#) 감소 {(floorRemoved < 0 ? "미관측" : "#")}, 수령자 전체 가방·착용 {receiverShape}, 지정 대상 관측 {_sawRecipient}, 지정 pickup 요청 {_pickupReceipt}. 수령 귀속 미확인, 재전송 없음";
        ResultStage = _deliveryObservation;
        // The give step fails after 6 seconds without a receipt and records what remains on the floor.
        if (_move.mode == "give" && AIGiveLimits.Over(AIBrain.CraftScriptGive(_move.goal), true, 0f, now - _sentAt) != null)
        {
            bool onFloor = _floor != Entity.Null && em.Exists(_floor) || removed > 0;
            if (onFloor)
            {
                int put = removed > 0 ? removed : _move.count;
                string words = AIGiveLimits.FloorWords(_move.beforeFrom.objectID.ToString(), put, string.IsNullOrEmpty(_move.recipientName) ? "수령자" : _move.recipientName);
                AIInventory.NoteFloor(_move.goal, words, put, _bagBefore >= 0 ? Math.Max(0, _bagBefore - put) : -1, _move.beforeFrom.objectID.ToString(), now, AIInventory.Info(_move.beforeFrom)?.isStackable != false, _move.beforeFrom.variation, _move.beforeFrom.amount);   // 검수 G1-a: the bag right after the put down
            }
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(
                $"내려놓은 뒤 {(int)AIGiveLimits.ReceiptSeconds}초 안에 수령 확인 안 됨(수령 한도){(onFloor ? " " + AIGiveLimits.FloorMark : "")}. {_deliveryObservation}",
                $"내려놓은 뒤 #초 안에 수령 확인 안 됨(수령 한도){(onFloor ? " " + AIGiveLimits.FloorMark : "")}. {_deliveryObservationShape}"));
        }
        if (now - _sentAt > 6f) ObserveOnce($"inventory-drop-pending:{removed}:{floorRemoved}:{gained}:{recipientNow}", _deliveryObservation);
        return BodyInput.Idle;
    }
    // Called both from the ordinary skill tick and from the server inventory consumer boundary.
    // This method records facts only. Completion and model notifications stay in the owning AI scope.
    internal void CaptureDelivery(World world, bool sourcePhase = false)
    {
        if (!_sent || Status != SkillStatus.Running || _floorBefore == null || _ambiguousFloor) return;
        var em = world.EntityManager;
        if (_floor == Entity.Null && sourcePhase)
        {
            Entity match = Entity.Null;
            int matches = 0;
            foreach (var floor in Floor(world, _dropPosition))
                if (!_floorBefore.Contains(floor.Key) && AIInventory.Identity(floor.Value, _move.beforeFrom) &&
                    AIInventory.Quantity(floor.Value) == _move.count &&
                    (AIInventory.Info(_move.beforeFrom)?.isStackable == true || floor.Value.amount == _move.beforeFrom.amount))
                {
                    // DropItem marks its dropper before auto-pickup changes targetEntity.
                    var source = em.GetComponentData<PickUpItemCD>(floor.Key);
                    if (source.targetEntity != _sender || source.state != PickUpItemState.BlockPickupUntilReEnterStart) continue;
                    if (_move.mode == "give")
                    {
                        if (!AIInventory.Read(world, _sender, _move.from, out var current)) continue;
                        int left = current.objectID == ObjectID.None ? 0 : AIInventory.Identity(current, _move.beforeFrom) ? AIInventory.Quantity(current) : -1;
                        if (left < 0 || AIInventory.Quantity(_move.beforeFrom) - left != _move.count) continue;
                    }
                    match = floor.Key; matches++;
                }
            if (matches > 1) { _ambiguousFloor = true; return; }
            if (matches == 1 && AIInventory.Read(world, match, 0, out var initial))
            { _floor = match; _floorInitial = initial; Facts.Add("new floor entity observed " + match); }
        }
        if (_floor == Entity.Null || !em.Exists(_floor) || !em.HasComponent<PickUpItemCD>(_floor)) return;
        var pickup = em.GetComponentData<PickUpItemCD>(_floor);
        bool pulling = pickup.state == PickUpItemState.IsBeingPickedUp || pickup.state == PickUpItemState.ForcePickUp || pickup.state == PickUpItemState.HasBeenPickedUp;
        if (_move.mode == "drop")
        {
            if (pulling && pickup.targetEntity != Entity.Null && !_pickupReceipt)
            {
                _pickupTarget = AITeammates.PlayerName(em, pickup.targetEntity);
                _pickupReceipt = pickup.state == PickUpItemState.HasBeenPickedUp;
            }
            return;
        }
        if (pickup.targetEntity == _move.recipient && pulling) _sawRecipient = true;
        if (pickup.targetEntity == _move.recipient && pickup.state == PickUpItemState.HasBeenPickedUp) _pickupReceipt = true;
        if (pickup.targetEntity != Entity.Null && pickup.targetEntity != _move.recipient && pulling) { _otherRecipient = true; _otherTaker = pickup.targetEntity; }   // unusedfix-8 결함 A3: the taker kept
    }
    internal bool DeliveryWatchActive(World world) => _sent && Status == SkillStatus.Running && world.EntityManager.Exists(_sender);
    public override void Cleanup(World world)
    {
        _sourceObserver?.Forget(this);
        _sourceObserver = null;
        _deliveryObserver?.Forget(this);
        _deliveryObserver = null;
        if (_drop?.Pending == true && Status != SkillStatus.Done)
        {
            _drop.Interrupt(_floor != Entity.Null, _pickupTarget, _pickupReceipt);
            Reason += " · " + _drop.Summary();
        }
        _walk.Stop();
        if (_errandSub != null) { _errandSub.Cleanup(world); _errandSub = null; }
        if (_errandWalk != null) { _errandWalk.Cleanup(world); _errandWalk = null; }
        if (_move != null && AIInventory.Errand(_move.mode)) AIInventory.CloseChest();   // an interrupted errand never leaves a chest open
        if (DirectUse && Status == SkillStatus.Cancelled)
            Reason += (_useRestore ? " — 사용 후 원래 핫바 복원 확인 전에 끝남" : UseInputSent ? " — 사용 입력을 보낸 뒤 결과 확인 전에 끝남" : " — 사용 입력을 보내기 전에 끝남") + (_swapNote == "" ? "" : " · " + _swapNote);
        CleanupUseRestore(world);
        if (Status == SkillStatus.Cancelled && !_cancelNoted && _move != null && (_move.mode == "errand_look" && MoveGoalKind == GoalKind.Look || _move.mode == "errand_sort" && MoveGoalKind == GoalKind.SortChest))
        { _cancelNoted = true; Reason += _move.mode == "errand_look" ? " — 상자를 열어 보기 전에 끝남" : SortRequested ? " — 정렬 요청을 보낸 뒤 결과 확인 전에 끝남" : " — 정렬 요청을 보내기 전에 끝남"; }
    }
    private bool _cancelNoted;
    public override string Progress(World world, Entity player) => _useRestore ? "사용 후 원래 핫바 복원 관측 중" : _sent ? (_move.IsFloorMove ? _deliveryObservation : "정상 인벤토리 요청의 실제 양 슬롯/손 상태를 관측 중") : _move?.label ?? "선택 없음";
}

// 2026-11-08 빈 선택지 B2 (일괄 보관·정리, 사용자 결정 "넣음") and B3 (착용 프리셋 전환·비활성 프리셋 보기).
// Each is one normal game request (Create.Sort / QuickStack / QuickStackToNearbyChests) or the preset input the game
// reads from ClientInput.equipmentPresetIndex (SelectedEquipmentChangeSystem). The AI chooses them in the bag tree.
public static class AIInventoryBulk
{
    internal static bool Owns(string mode) => mode == "quickstack_nearby" || mode == "quickstack_chest" || mode == "sort_bag" || mode == "sort_chest" || mode == "preset";
    // InventoryUtility.GetNearbyChestsForAutoStackingByDistance: radius 10, at most 20 chests (physics overlap; here the
    // chests in view within that radius approximate it for the prediction and the observed result).
    internal const float NearbyRadius = 10f;
    internal static List<Entity> NearbyChests(World world, Entity player)
    {
        var l = new List<Entity>();
        foreach (var c in AIBase.ChestsInView(world, player)) if (c.dist <= NearbyRadius && l.Count < 20) l.Add(c.entity);
        return l;
    }
    private static bool Holds(World world, Entity chest, ContainedObjectsBuffer item, bool stackableOnly)
    {
        var em = world.EntityManager; if (!em.HasBuffer<InventoryBuffer>(chest)) return false;
        if (stackableOnly && AIInventory.Info(item)?.isStackable != true) return false;
        var inventories = em.GetBuffer<InventoryBuffer>(chest, true); if (inventories.Length == 0) return false;
        for (int i = inventories[0].startIndex; i < inventories[0].startIndex + inventories[0].size; i++)
            if (AIInventory.Read(world, chest, i, out var x) && x.objectID == item.objectID && x.variation == item.variation)
                return AIInventory.HasStoreRoom(world, chest, item);   // D8 (2026-11-10): a full chest (no stack room, no empty slot) takes nothing
        return false;
    }
    // Carried items (hotbar, bag, pouches) of a kind the target chests already hold: what the game quick stack would move.
    internal static List<string> Matches(World world, Entity player, List<Entity> chests, bool stackableOnly)
    {
        var names = new List<string>(); var seen = new HashSet<string>();
        foreach (int i in AIInventory.CarriedSlots(world, player))
        {
            if (!AIInventory.Read(world, player, i, out var item) || item.objectID == ObjectID.None) continue;
            foreach (var chest in chests) if (Holds(world, chest, item, stackableOnly)) { if (seen.Add(item.objectID + "#" + item.variation)) names.Add($"{item.objectID}(칸 {i})"); break; }
        }
        return names;
    }
    private static int Items(World world, Entity entity, int start, int end)
    {
        int n = 0; for (int i = start; i < end; i++) if (AIInventory.Read(world, entity, i, out var x) && x.objectID != ObjectID.None) n++;
        return n;
    }
    internal static int ActivePreset(World world, Entity player)
    {
        var em = world.EntityManager;
        return em.Exists(player) && em.HasComponent<ActiveEquipmentPresetCD>(player) ? em.GetComponentData<ActiveEquipmentPresetCD>(player).Value : 0;
    }
    internal static int PresetCount(World world, Entity player)
    {
        var em = world.EntityManager;
        return em.Exists(player) && em.HasBuffer<EquipmentPresetsBuffer>(player) ? em.GetBuffer<EquipmentPresetsBuffer>(player, true).Length : 0;
    }
    // The worn items of one preset (also an inactive one, which the active gear list does not show).
    internal static string PresetText(World world, Entity player, int preset)
    {
        var em = world.EntityManager; if (!em.HasBuffer<EquipmentPresetsBuffer>(player)) return "프리셋 정보 없음";
        var presets = em.GetBuffer<EquipmentPresetsBuffer>(player, true); if (preset < 0 || preset >= presets.Length) return "프리셋 범위 밖";
        var e = presets[preset].equipment; var parts = new List<string>();
        void Add(string name, int slot) { if (AIInventory.Read(world, player, slot, out var item) && item.objectID != ObjectID.None) parts.Add($"{name}={AIInventory.Text(item)}"); }
        Add("head", e.helmSlotIndex); Add("chest", e.breastSlotIndex); Add("legs", e.pantsSlotIndex); Add("necklace", e.necklaceSlotIndex);
        Add("ring1", e.ring1SlotIndex); Add("ring2", e.ring2SlotIndex); Add("offhand", e.offHandIndex);
        return parts.Count == 0 ? "착용 장비 없음" : string.Join(", ", parts);
    }
    // kind: "bag" (sort / quick stack to nearby chests), "chest" (the opened chest), "presets".
    internal static List<AIInventoryMove> Moves(World world, Entity player, string kind, Entity chest, bool sortOnly = false)
    {
        var result = new List<AIInventoryMove>();
        void Add(AIInventoryMove m) { m.fromEntity = player; if (m.toEntity == Entity.Null) m.toEntity = player; m.key = $"inventory:{m.mode}:{m.chest.Index}.{m.chest.Version}:{m.preset}"; m.normalizedKey = $"inventory:{m.mode}:#:#"; if (AIInventory.Stale(world, player, m) == null) result.Add(m); }
        if (kind == "bag")
        {
            Add(new AIInventoryMove { mode = "sort_bag", label = "가방 정렬 — 게임 정렬: 같은 물품을 먼저 합친 뒤 종류순으로 정렬. 정렬 순서는 핫바 0~9 칸을 건너뛰지만, 같은 물품 합치기로 핫바 스택이 가방 스택에 합쳐질 수 있음" });
            if (sortOnly) return result;
            var nearby = NearbyChests(world, player); var names = Matches(world, player, nearby, false);
            if (!AIShare.QuickStackOff(world, nearby))   // 상자분류정리 K5 4-3-4: no quick stack into the sorted base (off: always offered as before)
            Add(new AIInventoryMove { mode = "quickstack_nearby", label = $"근처 상자 {nearby.Count}개(10칸 안)에 같은 종류 빠른 쌓기 — 그 상자들에 이미 든 종류인 물품: {string.Join(", ", names)}. 핫바·파우치 칸도 포함" });
        }
        else if (kind == "chest")
        {
            var names = Matches(world, player, new List<Entity> { chest }, true);
            if (!AIShare.QuickStackOff(world, new List<Entity> { chest }))   // 상자분류정리 K5 4-3-4
            Add(new AIInventoryMove { mode = "quickstack_chest", toEntity = chest, chest = chest, label = $"열린 상자에 같은 종류 빠른 쌓기 — 상자에 이미 든, 쌓을 수 있는 물품: {string.Join(", ", names)}(가방·핫바·파우치에서)" });
            Add(new AIInventoryMove { mode = "sort_chest", toEntity = chest, chest = chest, label = "열린 상자 정렬 — 같은 물품을 합친 뒤 종류순으로 정렬" });
        }
        else if (kind == "presets")
        {
            int active = ActivePreset(world, player);
            for (int k = 0; k < PresetCount(world, player); k++) if (k != active)
                Add(new AIInventoryMove { mode = "preset", preset = k, label = $"착용 프리셋 {k + 1}로 전환(현재 {active + 1}) — 프리셋 {k + 1} 착용: {PresetText(world, player, k)}" });
        }
        return result;
    }
    internal static string Stale(World world, Entity player, AIInventoryMove m) => StaleFact(world, player, m)?.Text;
    internal static FailureReasonFact? StaleFact(World world, Entity player, AIInventoryMove m)
    {
        var em = world.EntityManager;
        if (m.fromEntity != player) return FailureReasonFact.Fixed("정리 요청의 주체가 이 캐릭터가 아님");
        switch (m.mode)
        {
            case "sort_bag":
            {
                int start = AIInventory.MainStart(world, player), end = AIInventory.MainEnd(world, player);
                return Items(world, player, math.min(end, start + 10), end) >= 2 ? (FailureReasonFact?)null : FailureReasonFact.Fixed("정렬할 가방 물품(핫바 밖)이 2개 미만", "정렬할 가방 물품(핫바 밖)이 #개 미만");
            }
            case "quickstack_nearby":
            {
                var nearby = NearbyChests(world, player);
                if (nearby.Count == 0) return FailureReasonFact.Fixed("10칸 안에 보이는 상자가 없음", "#칸 안에 보이는 상자가 없음");
                return Matches(world, player, nearby, false).Count > 0 ? (FailureReasonFact?)null : FailureReasonFact.Fixed("근처 상자에 이미 든 종류의 물품이 가방·파우치에 없음");
            }
            case "quickstack_chest": case "sort_chest":
            {
                if (!AIInventory.OwnChest(world, m.chest)) return FailureReasonFact.Fixed("상자가 사라졌거나 형식이 바뀜");
                if (math.distance(AIBody.Pos(world, player).xz, em.GetComponentData<LocalTransform>(m.chest).Position.xz) > AIBase.ChestReach) return FailureReasonFact.Fixed("상자를 조작할 거리 밖");
                if (!AIInventory.MenuChestOpened(world, player, m.chest)) return FailureReasonFact.Fixed("먼저 상자를 열어 살펴봐야 함");
                var inventories = em.GetBuffer<InventoryBuffer>(m.chest, true); if (inventories.Length == 0) return FailureReasonFact.Fixed("상자 인벤토리 설정 없음");
                if (m.mode == "sort_chest") return Items(world, m.chest, inventories[0].startIndex, inventories[0].startIndex + inventories[0].size) >= 2 ? (FailureReasonFact?)null : FailureReasonFact.Fixed("정렬할 상자 물품이 2개 미만", "정렬할 상자 물품이 #개 미만");
                if (inventories[0].canOnlyContainOneItemPerSlot) return FailureReasonFact.Fixed("한 칸에 하나만 드는 상자는 빠른 쌓기를 받지 않음");
                return Matches(world, player, new List<Entity> { m.chest }, true).Count > 0 ? (FailureReasonFact?)null : FailureReasonFact.Fixed("상자에 이미 든, 쌓을 수 있는 물품이 가방·파우치에 없음");
            }
            case "preset":
            {
                int count = PresetCount(world, player);
                if (count == 0 || !em.HasComponent<ActiveEquipmentPresetCD>(player)) return FailureReasonFact.Fixed("착용 프리셋을 읽을 수 없음");
                if (m.preset < 0 || m.preset >= count) return FailureReasonFact.Fixed("프리셋 번호 범위 밖");
                return m.preset == ActivePreset(world, player) ? FailureReasonFact.Fixed("이미 활성인 프리셋") : (FailureReasonFact?)null;
            }
        }
        return FailureReasonFact.Fixed("아직 연결되지 않은 정리 동작");
    }
    internal static bool Queue(World world, Entity player, AIInventoryMove m)
    {
        switch (m.mode)
        {
            case "sort_bag": return AICraft.QueueInventoryChange(world, player, Create.Sort(player, true));
            case "sort_chest": return AICraft.QueueInventoryChange(world, player, Create.Sort(m.chest, false));
            case "quickstack_chest": return AICraft.QueueInventoryChange(world, player, Create.QuickStack(player, m.chest));
            default: return AICraft.QueueInventoryChange(world, player, Create.QuickStackToNearbyChests(player));
        }
    }
    private static List<Entity> Watched(World world, Entity player, AIInventoryMove m)
    {
        var l = new List<Entity> { player };
        if (m.mode == "quickstack_nearby") l.AddRange(NearbyChests(world, player));
        else if (m.chest != Entity.Null) l.Add(m.chest);
        return l;
    }
    internal static Dictionary<Entity, ContainedObjectsBuffer[]> Snapshot(World world, Entity player, AIInventoryMove m)
    {
        var result = new Dictionary<Entity, ContainedObjectsBuffer[]>(); var em = world.EntityManager;
        foreach (var e in Watched(world, player, m))
            if (em.Exists(e) && em.HasBuffer<ContainedObjectsBuffer>(e)) { var b = em.GetBuffer<ContainedObjectsBuffer>(e, true); var copy = new ContainedObjectsBuffer[b.Length]; for (int i = 0; i < b.Length; i++) copy[i] = b[i]; result[e] = copy; }
        return result;
    }
    private static int CarriedUnits(World world, Entity player, Func<int, ContainedObjectsBuffer> read)
    {
        int n = 0; foreach (int i in AIInventory.CarriedSlots(world, player)) n += AIInventory.Quantity(read(i));
        return n;
    }
    // The observed result: the slots that changed, and for a quick stack the carried units that left the player.
    // Review L2: a sort is only a reorder of the sorted inventory (its item totals unchanged); a quick stack is the carried
    // units that left the player. Any other slot change (an auto pickup, another player's chest use) is not the result.
    internal static string Diff(World world, Entity player, AIInventoryMove m, Dictionary<Entity, ContainedObjectsBuffer[]> before, out int moved)
    {
        moved = 0; if (before == null) return null; var em = world.EntityManager;
        Func<Entity, int, ContainedObjectsBuffer> nowAt = (e, i) => em.Exists(e) && em.HasBuffer<ContainedObjectsBuffer>(e) && i < em.GetBuffer<ContainedObjectsBuffer>(e, true).Length ? em.GetBuffer<ContainedObjectsBuffer>(e, true)[i] : default;
        if (m.mode == "sort_bag" || m.mode == "sort_chest")
        {
            Entity target = m.mode == "sort_bag" ? player : m.chest;
            if (!before.TryGetValue(target, out var was)) return null;
            var slots = new List<int>();
            if (m.mode == "sort_bag") slots.AddRange(AIInventory.CarriedSlots(world, player)); else for (int i = 0; i < was.Length; i++) slots.Add(i);
            int changed = 0; var totals = new Dictionary<(ObjectID, int), long>();
            foreach (int i in slots)
            {
                var a = i < was.Length ? was[i] : default; var b = nowAt(target, i);
                if (!b.EqualsExact(a)) changed++;
                if (a.objectID != ObjectID.None) { totals.TryGetValue((a.objectID, a.variation), out long n); totals[(a.objectID, a.variation)] = n + a.amount; }
                if (b.objectID != ObjectID.None) { totals.TryGetValue((b.objectID, b.variation), out long n); totals[(b.objectID, b.variation)] = n - b.amount; }
            }
            if (changed == 0) return null;
            foreach (var t in totals.Values) if (t != 0) return null;   // something else changed the contents: not the sort's result; keep observing
            return $"{(m.mode == "sort_bag" ? "가방 정렬" : "상자 정렬")} 실제 칸 순서 변화 {changed}칸 관측(물품 종류별 총량 그대로)";
        }
        if (before.TryGetValue(player, out var mine))
        {
            int was = CarriedUnits(world, player, i => i < mine.Length ? mine[i] : default);
            int left = CarriedUnits(world, player, i => AIInventory.Read(world, player, i, out var x) ? x : default);
            moved = math.max(0, was - left);
        }
        if (moved == 0) return null;
        long gained = 0;
        foreach (var kv in before)
        {
            if (kv.Key == player) continue;
            for (int i = 0; i < kv.Value.Length; i++) gained += AIInventory.Quantity(nowAt(kv.Key, i)) - AIInventory.Quantity(kv.Value[i]);
        }
        string what = m.mode == "quickstack_chest" ? "열린 상자 빠른 쌓기" : "근처 상자 빠른 쌓기";
        return $"{what}: 가방·파우치에서 빠진 수량 {moved}개, 지켜본 상자 쪽 증가 {math.max(0L, gained)}개"
            + (m.mode == "quickstack_nearby" ? "(게임은 물품을 떨어뜨려 상자로 끌어당김; 증가가 적으면 아직 끌려가는 중이거나 지켜보지 않은 상자로 갔을 수 있음)" : "");
    }
}
