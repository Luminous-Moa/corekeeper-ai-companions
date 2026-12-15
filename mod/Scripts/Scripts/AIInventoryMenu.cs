// The current goal's chest errands and direct inventory rows, and the idle chest errands. Each row carries a normal game operation.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal sealed class AIInventoryMenuFrame
{
    internal bool hasChest, unconfirmedNamed;
    internal int errandSlot = -1, errandVariation = -1, errandDur = -1;   // 안 쓰는 물건 정리 X7b (5-2): a take of one marked chest slot (-1: by name)
    internal ObjectID chestId;
    internal int2 chestTile;
    internal int slot = -1;
    internal ContainedObjectsBuffer before;
}

public static partial class AIInventoryMenu
{
    private sealed class Item
    {
        internal Entity source;
        internal int slot;
        internal string location;
        internal ContainedObjectsBuffer value;
    }
    private static AIBase.ChestMem Memory(AIInventoryMenuFrame frame) => frame != null && frame.hasChest ?
        AIBase.KnownChests().Find(c => c.id == frame.chestId && math.all(c.tile == frame.chestTile)) : null;
    private static bool Readable(World world, Entity player) => world != null && world.IsCreated && world.EntityManager.Exists(player) &&
        world.EntityManager.HasBuffer<ContainedObjectsBuffer>(player) && world.EntityManager.HasBuffer<InventoryBuffer>(player);

    private static List<Item> Items(World world, Entity player)
    {
        var result = new List<Item>(); if (!Readable(world, player)) return result;
        var seen = new HashSet<int>();
        void Add(Entity source, int slot, string location)
        {
            if (!seen.Add(slot) || !AIInventory.Read(world, source, slot, out var value) || value.objectID == ObjectID.None) return;
            result.Add(new Item { source = source, slot = slot, location = location, value = value });
        }
        for (int i = AIInventory.MainStart(world, player); i < AIInventory.MainEnd(world, player); i++) Add(player, i, i < 10 ? "핫바 " + i : "가방 " + i);
        // 2026-11-08 B1: the separate inventories of worn pouches (game puts matching pickups there first).
        foreach (var pouch in AIInventory.Pouches(world, player)) for (int i = pouch.start; i < pouch.end; i++) Add(player, i, $"파우치{pouch.pouch + 1} 칸 {i}");
        foreach (var gear in AIInventory.GearSlots(world, player)) Add(player, gear.slot, $"현재 착용 {gear.name} 슬롯 {gear.slot}");
        return result;
    }
    // 검수 2 N-F4 (2026-11-10): on the take side the goal item is a need from chests only for a goal that takes it out of a
    // chest (Take, a chest its where allows), or that uses it (Equip, Hold, Give) while the bag has none — a store goal's
    // item, or a chest outside the take goal's where, is no need (the chest facts and the errand rows' need words use this
    // one definition)
    private static bool GoalNeedsFromChest(World world, Entity player, AIBase.ChestMem memory, ObjectID id)
    {
        var g = AIGoals.Goal;
        if (id == ObjectID.None || GoalItem() != id) return false;
        if (g.kind == GoalKind.Take) return memory == null || AIInventory.ChestWhere(world, player, g.where, memory, g.item);   // 기지 자원 원칙 ③-1: a take's where
        // 가방상자 검수 3 r3: only carried slots count (a worn ring is not one to wear again); a give needs the rest of its count
        int carried = 0; foreach (var i in Items(world, player)) if (i.value.objectID == id && i.source == player && AIInventory.IsCarried(world, player, i.slot)) carried += AIInventory.Quantity(i.value);
        if (g.kind == GoalKind.Equip || g.kind == GoalKind.Hold) return carried == 0;
        if (g.kind == GoalKind.Give) return carried < math.max(1, g.count - AIInventory.MovedForGoal(g));
        return false;
    }
    private static bool Needed(World world, Entity player, AIBase.ChestMem memory, ObjectID id) => AIBase.NeedFor(id) != null || GoalNeedsFromChest(world, player, memory, id);
    private static string NeedText(World world, Entity player, AIBase.ChestMem memory, ObjectID id)
    {
        var need = AIBase.NeedFor(id);
        string goal = GoalNeedsFromChest(world, player, memory, id) ? "현재 목표 품목" : null;
        if (need == null) return goal == null ? "" : " · " + goal;
        return " · 필요: " + need.why + (goal != null ? ", " + goal : "");
    }
    private static int Remembered(AIBase.ChestMem memory, ObjectID id) => memory != null && memory.openedUnix > 0 && memory.items != null && memory.items.TryGetValue(id, out int n) ? n : 0;
    // 기지 자원 원칙 1b (2026-11-15, live-k5/principle-gap.md 2-3 4): the chest words of the errand rows. A table copy's contents are no
    // memory ("기억 n개" → "n개", "기억보다" → "표보다"). Off: the words as before (no table copies).
    private static string MemoryWord(AIBase.ChestMem m) => m != null && m.fromTable ? "" : "기억 ";
    private static string ThanWord(AIBase.ChestMem m) => m != null && m.fromTable ? "표보다" : "기억보다";
    private static string Where(AIInventoryMenuFrame frame) => $"chest:{frame.chestTile.x},{frame.chestTile.y}";
    [ThreadStatic] private static bool _probeNoRoute;
    [ThreadStatic] private static int2? _nextPreferredChestTile;
    internal static void SetNextPreferredChest(int2? tile) => _nextPreferredChestTile = tile;

    private static bool TakeBagHasRoom(World world, Entity player, ObjectID item, Entity visibleChest = default)
        => CarriedHasRoomForTake(world, player, item, visibleChest);

    // Checks whether a directly named store/take goal passes the exact ChestErrand eligibility rules without requiring a cached route.
    internal static bool CanNamedChestErrandExceptRoute(World world, Entity player, AIObservation observation, AIGoal g, out AIBase.ChestMem memory)
    {
        memory = null;
        if (g == null || !g.IsReal || g.byCode || (g.kind != GoalKind.Store && g.kind != GoalKind.Take)) return false;
        bool store = g.kind == GoalKind.Store;
        if (AIInventory.GoalChestWhere(store ? "store" : "take", out int2 tile) == null) return false;
        if (!Readable(world, player)) return false;
        memory = AIChestStock.MemAt(tile.x, tile.y);
        if (memory == null) return false;
        var items = new List<ObjectID>();
        if (g.item != ObjectID.None) items.Add(g.item);
        else if (store) foreach (var x in AIBase.Storable(world, player, ObjectID.None)) if (!items.Contains(x.id)) items.Add(x.id);
        if (items.Count == 0) return false;
        if (!store && !TakeBagHasRoom(world, player, items[0], AIInventory.MenuVisibleChest(world, player, memory))) return false;
        var obs = observation ?? AIObservation.Take(world, player, false);
        _probeNoRoute = true;
        try
        {
            foreach (var it in items)
                if (ChestErrand(world, player, obs, "", g, memory, it) != null) return true;
            return false;
        }
        finally { _probeNoRoute = false; }
    }

    private static AICandidate ErrandLeaf(World world, Entity player, AIInventoryMenuFrame frame, string mode, ObjectID item, int count)
    {
        var memory = Memory(frame); if (memory == null) return null;
        string at = Where(frame);
        int routeSteps = 0;
        string route = "";
        if (!_probeNoRoute)
        {
            ChestApproachRoute(world, player, memory, out int approachSteps);
            if (approachSteps < 0) return null;
            route = AIInventory.ErrandRoute(world, player, memory, out routeSteps);
            if (routeSteps < 0) return null;
        }
        string label; int from = -1; ContainedObjectsBuffer source = default; int variation = -1;
        switch (mode)
        {
            case "errand_take":
                label = memory.openedUnix == 0
                    ? $"상자 {at}에서 {item} {count}개 꺼내기 — 고르면 그 상자로 걸어가 열고 꺼내 가방에 넣음. {AIStockScope.UnseenMark}, {route}. 도착해 열어 보고 {count}개보다 적으면 꺼내지 않고 지금 내용을 알림{NeedText(world, player, memory, item)}"
                    : $"상자 {at}에서 {item} {count}개 꺼내기 — 고르면 그 상자로 걸어가 열고 꺼내 가방에 넣음. {MemoryWord(memory)}{item} {Remembered(memory, item)}개({AIBase.ContentsWhen(memory)}), {route}. 도착해 {ThanWord(memory)} 적으면 꺼내지 않고 지금 내용을 알림{NeedText(world, player, memory, item)}";
                break;
            case "errand_store":
                from = frame.slot; source = frame.before; variation = frame.before.variation; item = frame.before.objectID;
                label = $"{SlotLabel(world, player, frame.slot)} {item} {count}개를 상자 {at}에 넣기 — 고르면 그 상자로 걸어가 열고 넣음. {MemoryWord(memory)}빈 칸 {memory.free}/{memory.slots}" + (Remembered(memory, item) > 0 ? $", 같은 {item} {Remembered(memory, item)}개" : "") + $"({(memory.openedUnix == 0 ? "연 적 없음" : AIBase.ContentsWhen(memory))}), {route}. 도착해 자리가 모자라면 넣지 않고 지금 내용을 알림";
                break;
            default:
                return null;
        }
        // 검수 1 F9 (2026-11-10): progress only for a chest the goal's where allows (a base store goal: a base chest); a chest
        // outside it says so
        var g = AIGoals.Goal;
        bool goalKind = g != null && item != ObjectID.None && (mode == "errand_take" && g.kind == GoalKind.Take || mode == "errand_store" && g.kind == GoalKind.Store) && (g.item == ObjectID.None || g.item == item);
        bool inWhere = goalKind && AIInventory.ChestWhere(world, player, g.where, memory, mode == "errand_take" ? item : ObjectID.None, mode == "errand_store");   // 기지 자원 원칙 ③-1: a take's where
        if (goalKind && !inWhere)
            label += $" · 목표의 장소({g.where}) 밖 상자라 목표 진척에 안 셈";
        var move = AIInventory.ErrandMove(mode, memory, item, variation, count, from, source, label);
        move.unconfirmedNamed = frame.unconfirmedNamed;
        if (frame.errandSlot >= 0) { move.errandSlot = frame.errandSlot; move.errandVariation = frame.errandVariation; move.errandDur = frame.errandDur; move.key += ":s" + frame.errandSlot; }   // X7b: that very slot
        if (AIInventory.Stale(world, player, move) != null) return null;
        bool progress = goalKind && inWhere;
        var candidate = AIInventory.MenuCandidate(move); candidate.progress = progress;
        return candidate;
    }
    private static string SlotLabel(World world, Entity player, int slot) => AIInventory.SlotName(world, player, slot);
    // The store / take goal's chest errand offered first: the named chest's errand, else the chest the rules choose
    // (ScriptChestErrand). Every errand it gives is marked goalChestDirect, named or not. null: no such errand, or the
    // bag cannot be read.
    internal static AICandidate GoalChestFirst(World world, Entity player, AIObservation observation, string currentKey)
    {
        if (!Readable(world, player)) return null;
        var direct = GoalChestDirect(world, player, observation, currentKey);
        if (direct != null) direct.goalChestDirect = true;
        return direct;
    }
    // The current inventory goal's item (GoalNeedsFromChest).
    private static ObjectID GoalItem()
    {
        var goal = AIGoals.Goal;
        return goal != null && AIInventory.OwnsGoal(goal) ? goal.item : ObjectID.None;
    }
    // The store / take goal's chest errand: the named chest errand first, or ScriptChestErrand when no chest is named.
    private static AICandidate GoalChestDirect(World world, Entity player, AIObservation observation, string currentKey)
    {
        var g = AIGoals.Goal;
        if (!AIInventory.OwnsGoal(g) || g.kind != GoalKind.Store && g.kind != GoalKind.Take) return null;
        var direct = g.item == ObjectID.None ? null : GoalChestErrand(world, player, observation, currentKey, g);
        if (direct == null) direct = ScriptChestErrand(world, player, observation, currentKey);
        return direct;
    }
    public static bool IsGoalChestDirect(AICandidate c) => c != null && c.goalChestDirect && c.inventory != null && AIInventory.Errand(c.inventory.mode);
    private static AICandidate GoalDirectLeaf(World world, Entity player, AIObservation observation, string currentKey)
    {
        var g = AIGoals.Goal;
        if (!AIInventory.OwnsGoal(g)) return null;
        if (g.kind == GoalKind.Unequip)
        {
            if (g.item == ObjectID.None && (string.IsNullOrEmpty(g.where) || g.where == "null") && g.slot < 0) return null;
            return GoalUnequipDirectLeaf(world, player, currentKey, g);
        }
        if (g.item == ObjectID.None || g.kind != GoalKind.Hold && g.kind != GoalKind.Equip) return null;
        AIInventoryMove best = null; int bestRank = int.MaxValue;
        foreach (var item in Items(world, player))
        {
            if (item.value.objectID != g.item || !AIInventory.IsCarried(world, player, item.slot)) continue;
            foreach (var move in AIInventory.MenuMoves(world, player, player, item.slot, g.kind == GoalKind.Hold ? "hold" : "equip", Entity.Null, Entity.Null, "", 1))
            {
                if (move.goal == null || move.key == currentKey) continue;
                int rank = move.from == move.to ? 0 : move.beforeTo.objectID == ObjectID.None ? 1 : 2;
                if (rank < bestRank) { best = move; bestRank = rank; }
            }
        }
        if (best == null) return null;
        return AIInventory.MenuCandidate(best);
    }
    private static AICandidate GoalUnequipDirectLeaf(World world, Entity player, string currentKey, AIGoal g)
    {
        AIInventoryMove best = null; int bestRank = int.MaxValue;
        var gears = AIInventory.GearSlots(world, player);
        foreach (var item in Items(world, player))
        {
            var gear = gears.Find(x => x.slot == item.slot);
            if (!AIInventory.MatchesUnequipGear(g, gear.slot, gear.name, item.value.objectID)) continue;
            foreach (var move in AIInventory.MenuMoves(world, player, player, item.slot, "unequip", Entity.Null, Entity.Null, "", 1))
            {
                if (move.goal == null || move.key == currentKey) continue;
                int rank = AIInventory.IsMain(world, player, move.to) ? 0 : 1;
                if (rank < bestRank) { best = move; bestRank = rank; }
            }
        }
        if (best == null) return null;
        return AIInventory.MenuCandidate(best);
    }
    // 검수 2 고칠 것 2 (탐침: 'Wood → 상자에 보관 → 뒤로 → 뒤로' closed and kept again 12 rounds, 180 decisions): a store / take goal
    // naming its chest (where chest:x,y) gets that chest's errand beside the kept entry — the goal's remainder (a store: what
    // the first carried slot of the item can give, keep honoured; a take: up to what the chest was seen holding). The chest
    // step's own errand leaf (ErrandLeaf: its known way, the goal progress); none when that leaf would not be goal progress.
    private static AICandidate GoalChestErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g)
    {
        bool store = g.kind == GoalKind.Store;
        string where = AIInventory.GoalChestWhere(store ? "store" : "take", out int2 tile); if (where == null) return null;
        var memory = AIBase.KnownChests().Find(m => math.all(m.tile == tile)); if (memory == null) return null;
        return ChestErrand(world, player, observation, currentKey, g, memory);
    }
    // 실행층 정비 ① 커밋 3 (design 2-4 · 2-6): the ① rules' rows of the current goal — loaded only while they are in charge
    // (AIBrain.CraftScriptLoad). Equip / hold: the direct leaf whatever the menu's hold. A store / take naming no chest: the
    // errand of the chest the rules choose — a take: the nearest remembered chest seen holding the item; a store: the nearest
    // chest the errand can put the amount into. null: none.
    internal static AICandidate ScriptDirectLeaf(World world, Entity player, AIObservation observation, string currentKey)
    {
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Equip && g.kind != GoalKind.Hold && g.kind != GoalKind.Unequip) return null;
        if (!Readable(world, player)) return null;
        return GoalDirectLeaf(world, player, observation, currentKey);
    }
    // Builds a chest errand candidate for a store/take goal. A named chest (where chest:x,y) stays pinned to that chest only.
    internal static AICandidate ScriptChestErrand(World world, Entity player, AIObservation observation, string currentKey, int2? preferredTile = null)
    {
        if (!preferredTile.HasValue && _nextPreferredChestTile.HasValue) { preferredTile = _nextPreferredChestTile; _nextPreferredChestTile = null; }
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Store && (g.kind != GoalKind.Take || !AIInventory.OwnsGoal(g)) || g.item == ObjectID.None && g.kind != GoalKind.Store) return null;
        bool named = AIInventory.GoalChestWhere(g.kind == GoalKind.Store ? "store" : "take", out int2 tile) != null;
        if (named && g.item != ObjectID.None) return null;   // a named chest with an item: its own direct row (GoalChestDirect)
        if (!Readable(world, player)) return null;
        var items = new List<ObjectID>();
        if (g.item != ObjectID.None) items.Add(g.item);
        else foreach (var x in AIBase.Storable(world, player, ObjectID.None)) if (!items.Contains(x.id)) items.Add(x.id);
        if (items.Count == 0) return null;
        if (AIBasePick.Is(g.where)) return PickedBaseErrand(world, player, observation, currentKey, g, items, preferredTile);   // 기지 선택: that base only
        bool baseWord = g.kind == GoalKind.Store && !named && AIInventory.IsBaseWhere(g.where);
        if (g.kind == GoalKind.Store && !named && (baseWord ? AIShare.StoreRoledChestsMain(world, player, items, out var roled) : AIShare.StoreRoledChests(world, player, items, out roled)))
        {
            if (preferredTile.HasValue)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (rm, rit) in roled)
                    {
                        if (!math.all(rm.tile == preferredTile.Value)) continue;
                        var rl = ChestErrandCore(world, player, observation, currentKey, g, rm, rit, pass == 1);
                        if (rl != null) return rl;
                    }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var (rm, rit) in roled)
                {
                    var rl = ChestErrandCore(world, player, observation, currentKey, g, rm, rit, pass == 1);
                    if (rl != null) return rl;
                }
            return null;
        }
        var chests = ScriptChestOrder(world, player, observation.pos.xz, g, named, tile, baseWord, out bool mainNext);
        if (g.kind == GoalKind.Take)
        {
            if (preferredTile.HasValue)
            {
                var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
                if (pref != null)
                {
                    for (int pass = 0; pass < 2; pass++)
                        foreach (var it in items)
                        {
                            var vis = AIInventory.MenuVisibleChest(world, player, pref);
                            bool holds = vis != Entity.Null ? AIInventory.ChestCount(world, vis, it, -1) > 0 : Remembered(pref, it) > 0;
                            bool unopened = vis == Entity.Null && pref.openedUnix == 0;
                            if (pass == 0 ? !holds : !unopened) continue;
                            var leaf = ChestErrand(world, player, observation, currentKey, g, pref, it);
                            if (leaf != null) return leaf;
                        }
                }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var memory in chests)
                    foreach (var it in items)
                    {
                        var vis = AIInventory.MenuVisibleChest(world, player, memory);
                        bool holds = vis != Entity.Null ? AIInventory.ChestCount(world, vis, it, -1) > 0 : Remembered(memory, it) > 0;
                        bool unopened = vis == Entity.Null && memory.openedUnix == 0;
                        if (pass == 0 ? !holds : !unopened) continue;
                        var leaf = ChestErrand(world, player, observation, currentKey, g, memory, it);
                        if (leaf != null) return leaf;
                    }
            return null;
        }
        if (preferredTile.HasValue)
        {
            var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
            if (pref != null)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var it in items)
                    {
                        var leaf = ChestErrandCore(world, player, observation, currentKey, g, pref, it, pass == 1);
                        if (leaf != null) return leaf;
                    }
            }
            if (mainNext && AIShare.StoreRoledChestsMain(world, player, items, out var prefMain))
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (mm, mit) in prefMain)
                    {
                        if (!math.all(mm.tile == preferredTile.Value)) continue;
                        var ml = ChestErrandCore(world, player, observation, currentKey, g, mm, mit, pass == 1);
                        if (ml != null) return ml;
                    }
            }
        }
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var memory in chests)
                foreach (var it in items)
                {
                    var leaf = ChestErrandCore(world, player, observation, currentKey, g, memory, it, pass == 1);
                    if (leaf != null) return leaf;
                }
            if (mainNext && AIShare.StoreRoledChestsMain(world, player, items, out var mainPicks))
                foreach (var (mm, mit) in mainPicks) { var ml = ChestErrandCore(world, player, observation, currentKey, g, mm, mit, pass == 1); if (ml != null) return ml; }
        }
        return null;
    }
    // the chests a store / take naming no chest (or an area, the base words) may go to, in the order they are tried: the failure memory's
    // order first (WayChestOrder: a chest a walk failed at lately, then one with no way found, after the others — a past failure never leaves
    // a chest out), then the nearest. mainNext: the main base's role chests come after them (상자-후보-기지밖 ⑥). The ① rules' blocked words
    // name the chests not gone to yet from the same list
    internal static List<AIBase.ChestMem> ScriptChestOrder(World world, Entity player, float2 here, AIGoal g, bool named, int2 tile, bool baseWord, out bool mainNext)
    {
        var chests = AIBase.KnownChests();
        if (named) chests = chests.FindAll(m => math.all(m.tile == tile));
        // base 통일: the base words — the main base's chests only (the goal counts only those: AIInventory.ChestWhere), sorting on or off; no
        // outpost chest first, no other base after (none there: no row — the base store's old take / place / make lines, AIBase.Candidates)
        if (baseWord) chests = chests.FindAll(m => AIInventory.BaseWhereChest(world, player, true, g.where, m.tile));   // 보관base-통합: the one chest rule (검수 사소 3: with a base area's area)
        // 상자-후보-기지밖 F1: sorting on and the roles not deciding — a store naming no chest or area offers no chest outside every world base
        // here too (AIBase.Candidates' rule A, AIChestSort.StoreChestOffered); off: every known chest as before
        // F1 검수 사소 2: nor a chest of a sorted base (AIShare.PrepStoreOk, Candidates' K5 3-7 1 · 4 — no 'any chest' store into it; the roles
        // place things there); a store naming an area keeps every chest as asked
        mainNext = false;
        if (g.kind == GoalKind.Store && !named && AITestSwitches.ChestSortActive)
        {
            bool namedWhere = AIChestSort.StoreNamesPlace(g.where, AIInventory.IsBaseWhere(g.where));
            chests = chests.FindAll(m => AIChestSort.StoreChestOffered(true, namedWhere, AIBase.InWorldBase(m.tile)) && (namedWhere || AIShare.PrepStoreOk(world, m.tile.x, m.tile.y)));
            mainNext = !namedWhere && !baseWord;   // base 통일: the base words are the main base already (no ⑥ step after)
        }
        chests.Sort((a, b) => { int r = AIWayLayer.Memory.ChestRank(a.tile).CompareTo(AIWayLayer.Memory.ChestRank(b.tile)); return r != 0 ? r : math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)); });
        return chests;
    }
    // 기지 선택 (2026-11-26, 사용자 결정 "기지를 선택할 수 있게 해줘" · 꺼내기도 "같이 하자"): a store / take whose where picks a base
    // (AIBasePick: base:main · base:tile:x,y) — that base's chests only, no other base after. A store into the main base with sorting on
    // and its roles deciding: each item's role chest (AIShare.StoreRoledChestsMain), nothing else; otherwise (an outpost — not sorted —,
    // sorting off, the roles not deciding) the base's known chests nearest first. A take: the base's chests remembered holding the item.
    // null: no row — the step ends blocked with the reason (AIBrain.CraftScript, AIBasePick.StoreWhy / TakeWhy)
    internal static AICandidate PickedBaseErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, List<ObjectID> items, int2? preferredTile = null)
    {
        if (!AIBasePick.Parse(g.where, out bool main, out _, out _)) return null;
        if (g.kind == GoalKind.Store && main && AITestSwitches.ChestSortActive && AIShare.StoreRoledChestsMain(world, player, items, out var picks))
        {
            if (preferredTile.HasValue)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (pm, pit) in picks)
                    {
                        if (!math.all(pm.tile == preferredTile.Value)) continue;
                        var pl = ChestErrandCore(world, player, observation, currentKey, g, pm, pit, pass == 1);
                        if (pl != null) return pl;
                    }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var (pm, pit) in picks) { var pl = ChestErrandCore(world, player, observation, currentKey, g, pm, pit, pass == 1); if (pl != null) return pl; }
            return null;
        }
        var here = observation.pos.xz;
        // 기지 선택 검수 사소 3: a store — no 'any chest' into the sorted main base (AIShare.PrepStoreOk, Candidates' K5 3-7 1 · 4): an outpost
        // whose range overlaps the main base's does not put things into the main base's chests past its roles (off: always true)
        var chests = AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(g.where, m.tile) && (g.kind != GoalKind.Store || AIShare.PrepStoreOk(world, m.tile.x, m.tile.y)));
        chests.Sort((a, b) => math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)));
        if (g.kind == GoalKind.Take)
        {
            if (preferredTile.HasValue)
            {
                var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
                if (pref != null)
                {
                    for (int pass = 0; pass < 2; pass++)
                        foreach (var it in items)
                        {
                            var vis = AIInventory.MenuVisibleChest(world, player, pref);
                            bool holds = vis != Entity.Null ? AIInventory.ChestCount(world, vis, it, -1) > 0 : Remembered(pref, it) > 0;
                            bool unopened = vis == Entity.Null && pref.openedUnix == 0;
                            if (pass == 0 ? !holds : !unopened) continue;
                            var leaf = ChestErrand(world, player, observation, currentKey, g, pref, it);
                            if (leaf != null) return leaf;
                        }
                }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var memory in chests)
                    foreach (var it in items)
                    {
                        var vis = AIInventory.MenuVisibleChest(world, player, memory);
                        bool holds = vis != Entity.Null ? AIInventory.ChestCount(world, vis, it, -1) > 0 : Remembered(memory, it) > 0;
                        bool unopened = vis == Entity.Null && memory.openedUnix == 0;
                        if (pass == 0 ? !holds : !unopened) continue;
                        var leaf = ChestErrand(world, player, observation, currentKey, g, memory, it);
                        if (leaf != null) return leaf;
                    }
            return null;
        }
        if (preferredTile.HasValue)
        {
            var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
            if (pref != null)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var it in items)
                    {
                        var leaf = ChestErrandCore(world, player, observation, currentKey, g, pref, it, pass == 1);
                        if (leaf != null) return leaf;
                    }
            }
        }
        for (int pass = 0; pass < 2; pass++)
            foreach (var memory in chests)
                foreach (var it in items)
                {
                    var leaf = ChestErrandCore(world, player, observation, currentKey, g, memory, it, pass == 1);
                    if (leaf != null) return leaf;
                }
        return null;
    }
    // 공용생활 (share-design-craft-review R3 2b): the idle work's owed deposit — the chest's store errand with no goal (a goal would
    // raise the goal revision and the stop report's answer would be dropped, 4-0), into the chest the 공용 ledger named (one I know:
    // AIBase.KnownChests — my memory; with basestock.on a base chest is the table's, K5 결함 1a). null: no such chest, no way,
    // nothing carried, or no room seen. 안 쓰는 물건 정리 X7a · X7b (design 5-1 · 5-2): slot — a marked gear piece's very slot (default -1: as before)
    internal static AICandidate IdleStoreRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, int slot = -1)
    {
        if (item == ObjectID.None || want <= 0 || !AIPlanCode.TileOf(where, out int cx, out int cy)) return null;
        if (!Readable(world, player)) return null;
        var memory = AIBase.KnownChests().Find(m => m.tile.x == cx && m.tile.y == cy); if (memory == null) return null;
        var carried = Items(world, player).Find(i => i.value.objectID == item && AIInventory.IsCarried(world, player, i.slot) && (slot == -1 || i.slot == slot));   // 안 쓰는 물건 정리 X7a · X7b: slot ≥ 0 that very slot; -2 none (a gear row whose piece is gone); -1 the first, as before
        if (carried == null) return null;
        int count = math.min(want, AIInventory.Quantity(carried.value)); if (count <= 0) return null;
        var visible = AIInventory.MenuVisibleChest(world, player, memory);
        bool stackableIdle = AIInventory.Info(carried.value)?.isStackable == true;
        if (visible != Entity.Null ? AIInventory.ChestRoom(world, visible, carried.value) < count : OutOfViewStoreFull(memory, item, stackableIdle, confirmedOnly: true)) return null;
        var frame = new AIInventoryMenuFrame { hasChest = true, chestId = memory.id, chestTile = memory.tile, slot = carried.slot, before = carried.value };
        var leaf = ErrandLeaf(world, player, frame, "errand_store", item, count);
        if (leaf == null || leaf.key == currentKey) return null;
        return leaf;
    }
    // 상자분류정리 K7 (design 5-1): the sort's take — IdleStoreRow's take form, the chest's take errand with no goal (a goal would raise the goal
    // revision, 4-0), out of a base chest I know (AIBase.KnownChests: the table's), no more than it was seen holding and than I may take
    // (ShareTakeCap: others' plan shares stay where they are). null: no such chest, no way, none there, none I may take. 안 쓰는 물건 정리 X7b (5-2):
    // slot · variation · dur — a marked piece's chest slot and the three (default -1: by name, as before)
    internal static AICandidate IdleTakeRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, int slot = -1, int variation = -1, int dur = -1)
    {
        if (item == ObjectID.None || want <= 0 || !AIPlanCode.TileOf(where, out int cx, out int cy)) return null;
        if (!Readable(world, player)) return null;
        var memory = AIShare.SortChestAt(cx, cy); if (memory == null) return null;   // the table's chest (KnownChests, through the sort's one place)
        int seen = Remembered(memory, item); if (seen <= 0) return null;
        int count = AIInventory.ShareTakeCap(memory.tile, item, seen, math.min(want, seen)); if (count <= 0) return null;
        var frame = new AIInventoryMenuFrame { hasChest = true, chestId = memory.id, chestTile = memory.tile, errandSlot = slot, errandVariation = variation, errandDur = dur };
        var leaf = ErrandLeaf(world, player, frame, "errand_take", item, count);
        if (leaf == null || leaf.key == currentKey) return null;
        return leaf;
    }
    // Checks whether an out-of-view chest memory confirms no room for storing an item (respecting stack merges and confirmed tables).
    internal static bool OutOfViewStoreFull(AIBase.ChestMem memory, ObjectID item, bool stackable, bool confirmedOnly)
    {
        if (memory == null || memory.free > 0) return false;
        bool fullKnown = confirmedOnly
            ? AIBaseStockTake.ConfirmedTable(memory.fromTable, memory.tableFresh, memory.openedUnix)
            : memory.openedUnix != 0;
        if (!fullKnown) return false;
        bool canMergeRemembered = stackable && item != ObjectID.None && Remembered(memory, item) > 0;
        return !canMergeRemembered;
    }

    // Evaluates whether a chest can still accept at least one of the storable items under the same visibility, stack-merge, and confirmed-table rules as store errands.
    internal static bool ChestMayAcceptStore(World world, Entity player, AIBase.ChestMem memory, IReadOnlyList<ObjectID> items, int goalSlot = -1)
    {
        if (memory == null) return false;
        var visible = AIInventory.MenuVisibleChest(world, player, memory);
        if (items == null || items.Count == 0)
            return visible != Entity.Null ? memory.free > 0 : !OutOfViewStoreFull(memory, ObjectID.None, false, confirmedOnly: true);
        var carriedAll = Readable(world, player) ? Items(world, player) : null;
        if (visible != Entity.Null)
        {
            foreach (var it in items)
            {
                if (it == ObjectID.None) continue;
                var carried = carriedAll?.Find(i => i.value.objectID == it && AIInventory.IsCarried(world, player, i.slot) && (goalSlot < 0 || i.slot == goalSlot));
                var sample = carried != null ? carried.value : new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = it, amount = 1 } };
                if (AIInventory.ChestRoom(world, visible, sample) > 0) return true;
            }
            return false;
        }
        foreach (var it in items)
        {
            if (it == ObjectID.None) continue;
            var carried = carriedAll?.Find(i => i.value.objectID == it && AIInventory.IsCarried(world, player, i.slot) && (goalSlot < 0 || i.slot == goalSlot));
            bool stackable = carried != null
                ? AIInventory.Info(carried.value)?.isStackable == true
                : PugDatabase.GetObjectInfo(it, 0)?.isStackable == true;
            if (!OutOfViewStoreFull(memory, it, stackable, confirmedOnly: true)) return true;
        }
        return false;
    }

    // 제작쪽 실기결함 5: item — the item of the errand (a store naming no item: one storable item of the bag); None: the goal's item
    private static AICandidate ChestErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, AIBase.ChestMem memory, ObjectID item = ObjectID.None)
        => ChestErrandCore(world, player, observation, currentKey, g, memory, item, false);

    private static AICandidate ChestErrandCore(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, AIBase.ChestMem memory, ObjectID item, bool allowStaleOutOfViewFull)
    {
        var it = item != ObjectID.None ? item : g.item;
        bool store = g.kind == GoalKind.Store;
        int left = g.count > 0 ? math.max(0, g.count - AIInventory.MovedForGoal(g)) : 0;
        var visible = AIInventory.MenuVisibleChest(world, player, memory);
        bool directNamed = !g.byCode && AIInventory.GoalChestWhere(store ? "store" : "take", out int2 goalTile) != null && math.all(goalTile == memory.tile);
        var frame = new AIInventoryMenuFrame { hasChest = true, chestId = memory.id, chestTile = memory.tile };
        AICandidate leaf;
        if (!store)
        {
            if (!TakeBagHasRoom(world, player, it, visible)) return null;
            int seen = visible != Entity.Null ? AIInventory.ChestCount(world, visible, it, -1) : Remembered(memory, it);
            bool confirmed = visible != Entity.Null || AIBaseStockTake.ConfirmedTable(memory.fromTable, memory.tableFresh, memory.openedUnix);
            bool allowUnopened = directNamed || (visible == Entity.Null && memory.openedUnix == 0);
            int unseen = seen <= 0 ? AIBaseStockTake.UnseenNamedTakeCount(allowUnopened, confirmed, g.count, AIInventory.MovedForGoal(g)) : -1;
            if (seen <= 0 && unseen < 0) return null;
            int count = unseen >= 0 ? unseen : AIBaseStockTake.ErrandTakeCount(true, g.count, AIInventory.MovedForGoal(g), seen); if (count <= 0) return null;
            count = AIInventory.ShareTakeCap(memory.tile, it, unseen >= 0 ? count : seen, count); if (count <= 0) return null;
            frame.unconfirmedNamed = !confirmed && allowUnopened;
            leaf = ErrandLeaf(world, player, frame, "errand_take", it, count);
        }
        else
        {
            var carried = Items(world, player).Find(i => i.value.objectID == it && AIInventory.IsCarried(world, player, i.slot) && (g.slot < 0 || i.slot == g.slot));
            if (carried == null) return null;
            int storeLeft = AIBaseStockTake.ErrandStoreLeft(g.count, AIInventory.MovedForGoal(g)); if (storeLeft == 0) return null;
            int count = AIInventoryRules.MoveCount(AIInventory.Available(world, player, it), AIInventory.Quantity(carried.value), left, g.keep); if (count <= 0) return null;
            bool stackable = AIInventory.Info(carried.value)?.isStackable == true;
            bool outOfViewFull = OutOfViewStoreFull(memory, it, stackable, directNamed || allowStaleOutOfViewFull);
            if (visible != Entity.Null ? AIInventory.ChestRoom(world, visible, carried.value) < count : outOfViewFull) return null;
            frame.slot = carried.slot; frame.before = carried.value;
            leaf = ErrandLeaf(world, player, frame, "errand_store", it, count);
        }
        if (leaf == null || leaf.key == currentKey || !leaf.progress) return null;
        return leaf;
    }
}
