// The current goal's chest errands and direct inventory rows, and the idle chest errands. Each row carries a normal game operation.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal sealed class AIInventoryMenuFrame
{
    internal bool hasChest, unconfirmedNamed, errandExactSlot;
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
        foreach (var gear in AIInventory.SlotsFor(world, player, SlotAct.Wear)) Add(player, gear.slot, $"현재 착용 {gear.name} 슬롯 {gear.slot}");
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

    private static AICandidate ErrandLeaf(World world, Entity player, AIInventoryMenuFrame frame, string mode, ObjectID item, int count, out ChestBlock block)
    {
        block = ChestBlock.Unknown();
        var memory = Memory(frame); if (memory == null) return null;
        string at = Where(frame);
        int routeSteps = 0;
        string route = "";
        if (!_probeNoRoute)
        {
            route = ChestApproachRoute(world, player, memory, out routeSteps, out _, out _);
            if (routeSteps >= 0) route = AIInventory.ErrandRoute(world, player, memory, out routeSteps);
            if (routeSteps < 0) { block = new ChestBlock(StepWhy.ChestNoWay, route, true); return null; }
        }
        string label; int from = -1; ContainedObjectsBuffer source = default; int variation = -1;
        switch (mode)
        {
            case "errand_take":
                label = frame.errandExactSlot
                    ? $"상자 {at}의 {frame.errandSlot}번 칸에서 {item} 최대 {count}개 꺼내기 — 다른 칸은 꺼내지 않음. {route}"
                    : memory.openedUnix == 0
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
        if (mode == "errand_take" && goalKind && inWhere) move.goal = g;
        move.unconfirmedNamed = frame.unconfirmedNamed;
        move.errandExactSlot = frame.errandExactSlot;
        if (frame.errandSlot >= 0) { move.errandSlot = frame.errandSlot; move.errandVariation = frame.errandVariation; move.errandDur = frame.errandDur; move.key += ":s" + frame.errandSlot + (frame.errandDur >= 0 ? ":n" + frame.errandDur : ""); }   // that very slot and piece: another piece that comes to the slot is another errand
        var stale = AIInventory.StaleFact(world, player, move, out var kind);
        if (stale.HasValue) { block = ChestBlock.FromErrand(kind, stale.Value.Text); return null; }
        block = null;
        bool progress = goalKind && inWhere;
        var candidate = AIInventory.MenuCandidate(move); candidate.progress = progress;
        return candidate;
    }
    private static string SlotLabel(World world, Entity player, int slot) => AIInventory.SlotName(world, player, slot);
    // The store / take goal's chest errand offered first: the named chest's errand, else the chest the rules choose
    // (ScriptChestErrand). Every errand it gives is marked goalChestDirect, named or not. null: no such errand, or the
    // bag cannot be read.
    internal static AICandidate GoalChestFirst(World world, Entity player, AIObservation observation, string currentKey, ChestBlocks blocks = null)
    {
        if (!Readable(world, player)) return null;
        var direct = GoalChestDirect(world, player, observation, currentKey, blocks);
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
    private static AICandidate GoalChestDirect(World world, Entity player, AIObservation observation, string currentKey, ChestBlocks blocks = null)
    {
        var g = AIGoals.Goal;
        if (!AIInventory.OwnsGoal(g) || g.kind != GoalKind.Store && g.kind != GoalKind.Take) return null;
        var direct = g.item == ObjectID.None ? null : GoalChestErrand(world, player, observation, currentKey, g, blocks);
        if (direct == null) direct = ScriptChestErrand(world, player, observation, currentKey, blocks: blocks);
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
        int pinnedMask = g.kind == GoalKind.Hold ? AIHotbarPinGame.ProtectedMask(world, player) : 0;
        AIInventoryMove best = null; int bestRank = int.MaxValue;
        foreach (var item in Items(world, player))
        {
            if (item.value.objectID != g.item || !AIInventory.IsCarried(world, player, item.slot)) continue;
            foreach (var move in AIInventory.MenuMoves(world, player, player, item.slot, g.kind == GoalKind.Hold ? "hold" : "equip", Entity.Null, Entity.Null, "", 1, AIGearSets.PresetOf(g.gearSet)))
            {
                if (move.goal == null || move.key == currentKey) continue;
                int rank = move.from == move.to ? 0 : 1 + AIHotbarPin.HoldHotbarRank(move.beforeTo.objectID == ObjectID.None,
                    (pinnedMask & (1 << move.to)) != 0);
                if (rank < bestRank) { best = move; bestRank = rank; }
            }
        }
        if (best == null) return null;
        return AIInventory.MenuCandidate(best);
    }
    private static AICandidate GoalUnequipDirectLeaf(World world, Entity player, string currentKey, AIGoal g)
    {
        AIInventoryMove best = null; int bestRank = int.MaxValue;
        var gears = AIInventory.SlotsFor(world, player, SlotAct.Wear);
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
    private static AICandidate GoalChestErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, ChestBlocks blocks)
    {
        bool store = g.kind == GoalKind.Store;
        string where = AIInventory.GoalChestWhere(store ? "store" : "take", out int2 tile); if (where == null) return null;
        var memory = AIBase.KnownChests().Find(m => math.all(m.tile == tile)); if (memory == null) return null;
        return ChestErrand(world, player, observation, currentKey, g, memory, blocks: blocks);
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
    internal static AICandidate ScriptChestErrand(World world, Entity player, AIObservation observation, string currentKey, int2? preferredTile = null, ChestBlocks blocks = null)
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
        if (items.Count == 0)
        {
            if (blocks != null) blocks.Scope = new ChestBlock(StepWhy.NoItem, "보관할 물품이 가방에 없음");
            return null;
        }
        if (AIBasePick.Is(g.where)) return PickedBaseErrand(world, player, observation, currentKey, g, items, preferredTile, blocks);   // 기지 선택: that base only
        bool baseWord = g.kind == GoalKind.Store && !named && AIInventory.IsBaseWhere(g.where);
        if (g.kind == GoalKind.Store && !named && AIShare.StoreRoledChestsFor(world, player, g.where, items, out var roled, blocks))
        {
            if (blocks != null && roled.Count == 0) blocks.RoleMiss = true;
            if (preferredTile.HasValue)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (rm, rit) in roled)
                    {
                        if (!math.all(rm.tile == preferredTile.Value)) continue;
                        var rl = ChestErrandCore(world, player, observation, currentKey, g, rm, rit, pass == 1, blocks);
                        if (rl != null) return rl;
                    }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var (rm, rit) in roled)
                {
                    var rl = ChestErrandCore(world, player, observation, currentKey, g, rm, rit, pass == 1, blocks);
                    if (rl != null) return rl;
                }
            return null;
        }
        var chests = ScriptChestOrder(world, player, observation.pos.xz, g, named, tile, baseWord, out bool mainNext);
        if (g.kind == GoalKind.Take) return TakeFirst(world, player, observation, currentKey, g, chests, items, preferredTile, blocks);
        if (preferredTile.HasValue)
        {
            var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
            if (pref != null)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var it in items)
                    {
                        var leaf = ChestErrandCore(world, player, observation, currentKey, g, pref, it, pass == 1, blocks);
                        if (leaf != null) return leaf;
                    }
            }
            if (mainNext && AIShare.StoreRoledChestsMain(world, player, items, out var prefMain, blocks))
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (mm, mit) in prefMain)
                    {
                        if (!math.all(mm.tile == preferredTile.Value)) continue;
                        var ml = ChestErrandCore(world, player, observation, currentKey, g, mm, mit, pass == 1, blocks);
                        if (ml != null) return ml;
                    }
            }
        }
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var memory in chests)
                foreach (var it in items)
                {
                    var leaf = ChestErrandCore(world, player, observation, currentKey, g, memory, it, pass == 1, blocks);
                    if (leaf != null) return leaf;
                }
            if (mainNext && AIShare.StoreRoledChestsMain(world, player, items, out var mainPicks, blocks))
                foreach (var (mm, mit) in mainPicks) { var ml = ChestErrandCore(world, player, observation, currentKey, g, mm, mit, pass == 1, blocks); if (ml != null) return ml; }
        }
        return null;
    }
    private static AICandidate TakeFirst(World world, Entity player, AIObservation observation, string currentKey, AIGoal g,
        List<AIBase.ChestMem> chests, List<ObjectID> items, int2? preferredTile, ChestBlocks blocks)
    {
        var pref = preferredTile.HasValue ? chests.Find(m => math.all(m.tile == preferredTile.Value)) : null;
        for (int group = pref == null ? 1 : 0; group < 2; group++)
            for (int pass = 0; pass < 2; pass++)
                foreach (var memory in chests)
                {
                    if ((group == 0) != ReferenceEquals(pref, memory)) continue;
                    foreach (var it in items)
                    {
                        bool unopened = memory.openedUnix == 0 && AIInventory.MenuVisibleChest(world, player, memory) == Entity.Null;
                        if ((pass == 1) != unopened) continue;
                        var leaf = ChestErrand(world, player, observation, currentKey, g, memory, it, blocks);
                        if (leaf != null) return leaf;
                    }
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
        if (baseWord) chests = chests.FindAll(m => AIInventory.BaseWhereChest(world, player, true, g.where, m.tile));
        if (g.kind == GoalKind.Take && (string.IsNullOrEmpty(g.where) || g.where == "null"))
        {
            var vis = AIInventory.VisibleChestTiles(world, player);
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            chests = chests.FindAll(m => AIInventory.IsActiveTakeChest(world, player, m, vis, unix));
        }
        // 상자-후보-기지밖 F1: sorting on and the roles not deciding — a store naming no chest or area offers no chest outside every world base
        // here too (AIBase.Candidates' rule A, AIChestSort.StoreChestOffered); off: every known chest as before
        // F1 검수 사소 2: nor a chest of a sorted base (AIShare.PrepStoreOk, Candidates' K5 3-7 1 · 4 — no 'any chest' store into it; the roles
        // place things there), a store naming an area too
        mainNext = false;
        if (g.kind == GoalKind.Store && !named && AITestSwitches.ChestSortActive)
        {
            bool namedWhere = AIChestSort.StoreNamesPlace(g.where, AIInventory.IsBaseWhere(g.where));
            chests = chests.FindAll(m => AIChestSort.StoreChestOffered(true, namedWhere, AIBase.InWorldBase(m.tile)) && AIShare.PrepStoreOk(world, m.tile.x, m.tile.y));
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
    internal static AICandidate PickedBaseErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, List<ObjectID> items, int2? preferredTile = null, ChestBlocks blocks = null)
    {
        if (!AIBasePick.Parse(g.where, out bool main, out _, out _)) return null;
        if (g.kind == GoalKind.Store && main && AITestSwitches.ChestSortActive && AIShare.StoreRoledChestsMain(world, player, items, out var picks, blocks))
        {
            if (blocks != null && picks.Count == 0) blocks.RoleMiss = true;
            if (preferredTile.HasValue)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var (pm, pit) in picks)
                    {
                        if (!math.all(pm.tile == preferredTile.Value)) continue;
                        var pl = ChestErrandCore(world, player, observation, currentKey, g, pm, pit, pass == 1, blocks);
                        if (pl != null) return pl;
                    }
            }
            for (int pass = 0; pass < 2; pass++)
                foreach (var (pm, pit) in picks) { var pl = ChestErrandCore(world, player, observation, currentKey, g, pm, pit, pass == 1, blocks); if (pl != null) return pl; }
            return null;
        }
        var here = observation.pos.xz;
        // 기지 선택 검수 사소 3: a store — no 'any chest' into the sorted main base (AIShare.PrepStoreOk, Candidates' K5 3-7 1 · 4): an outpost
        // whose range overlaps the main base's does not put things into the main base's chests past its roles (off: always true)
        var chests = AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(g.where, m.tile) && (g.kind != GoalKind.Store || AIShare.PrepStoreOk(world, m.tile.x, m.tile.y)));
        chests.Sort((a, b) => math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)));
        if (g.kind == GoalKind.Take) return TakeFirst(world, player, observation, currentKey, g, chests, items, preferredTile, blocks);
        if (preferredTile.HasValue)
        {
            var pref = chests.Find(m => math.all(m.tile == preferredTile.Value));
            if (pref != null)
            {
                for (int pass = 0; pass < 2; pass++)
                    foreach (var it in items)
                    {
                        var leaf = ChestErrandCore(world, player, observation, currentKey, g, pref, it, pass == 1, blocks);
                        if (leaf != null) return leaf;
                    }
            }
        }
        for (int pass = 0; pass < 2; pass++)
            foreach (var memory in chests)
                foreach (var it in items)
                {
                    var leaf = ChestErrandCore(world, player, observation, currentKey, g, memory, it, pass == 1, blocks);
                    if (leaf != null) return leaf;
                }
        return null;
    }
    // 공용생활 (share-design-craft-review R3 2b): the idle work's owed deposit — the chest's store errand with no goal (a goal would
    // raise the goal revision and the stop report's answer would be dropped, 4-0), into the chest the 공용 ledger named (one I know:
    // AIBase.KnownChests — my memory; with basestock.on a base chest is the table's, K5 결함 1a). null: no such chest, no way,
    // nothing carried, or no room seen. 안 쓰는 물건 정리 X7a · X7b (design 5-1 · 5-2): slot — a marked gear piece's very slot (default -1: as before)
    internal static AICandidate IdleStoreRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, int slot = -1)
        => IdleStoreRow(world, player, observation, item, want, where, currentKey, out _, slot);

    internal static AICandidate IdleStoreRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, out ChestBlock block, int slot = -1)
    {
        block = ChestBlock.Unknown();
        if (item == ObjectID.None || want <= 0 || !AIPlanCode.TileOf(where, out int cx, out int cy) || !Readable(world, player)) return null;
        var memory = AIBase.KnownChests().Find(m => m.tile.x == cx && m.tile.y == cy); if (memory == null) return null;
        return StoreRow(world, player, currentKey, memory, item, slot, want, -1, true, null, out block);
    }

    internal static AICandidate IdleTakeRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, int slot = -1, int variation = -1, int dur = -1)
        => IdleTakeRow(world, player, observation, item, want, where, currentKey, out _, slot, variation, dur);

    internal static AICandidate IdleTakeRow(World world, Entity player, AIObservation observation, ObjectID item, int want, string where, string currentKey, out ChestBlock block, int slot = -1, int variation = -1, int dur = -1, int? allowed = null, bool exactSlot = false, bool ignoreNoWay = false)
    {
        block = ChestBlock.Unknown();
        if (item == ObjectID.None || want <= 0 || !AIPlanCode.TileOf(where, out int cx, out int cy) || !Readable(world, player)) return null;
        var memory = AIBase.KnownChests().Find(m => m.tile.x == cx && m.tile.y == cy); if (memory == null) return null;
        return TakeRow(world, player, currentKey, memory, item, want, 0, false, null, out block, slot, variation, dur, allowed, exactSlot: exactSlot, ignoreNoWay: ignoreNoWay);
    }

    internal static int TakeStock(World world, Entity player, AIBase.ChestMem memory, ObjectID item, out Entity visible)
    {
        visible = memory == null ? Entity.Null : AIInventory.MenuVisibleChest(world, player, memory);
        if (visible != Entity.Null) return AIInventory.TryChestCount(world, visible, item, -1, out int n) ? n : -1;
        return memory == null || memory.openedUnix == 0 || memory.items == null ? -1 : Remembered(memory, item);
    }

    // Checks whether an out-of-view chest memory confirms no room for storing an item (respecting stack merges and confirmed tables).
    internal static bool OutOfViewStoreFull(AIBase.ChestMem memory, ContainedObjectsBuffer carried, bool stackable, bool confirmedOnly)
    {
        if (memory == null || memory.free > 0) return false;
        bool fullKnown = confirmedOnly
            ? AIBaseStockTake.ConfirmedTable(memory.fromTable, memory.tableFresh, memory.openedUnix)
            : memory.openedUnix != 0;
        if (!fullKnown) return false;
        if (!stackable || carried.objectID == ObjectID.None) return true;
        return memory.stacks != null ? !(memory.stacks.TryGetValue(AIInventory.KeyOf(carried), out int on) && on > 0) : Remembered(memory, carried.objectID) <= 0;
    }

    private static AICandidate ChestErrand(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, AIBase.ChestMem memory, ObjectID item = ObjectID.None, ChestBlocks blocks = null)
        => ChestErrandCore(world, player, observation, currentKey, g, memory, item, false, blocks);

    private static AICandidate ChestErrandCore(World world, Entity player, AIObservation observation, string currentKey, AIGoal g, AIBase.ChestMem memory, ObjectID item, bool allowStaleOutOfViewFull, ChestBlocks blocks = null)
    {
        var it = item != ObjectID.None ? item : g.item;
        bool store = g.kind == GoalKind.Store;
        if (!AIInventory.ChestWhere(world, player, g.where, memory, store ? ObjectID.None : it, store)) return null;
        int moved = AIInventory.MovedForGoal(g);
        bool directNamed = !g.byCode && AIInventory.GoalChestWhere(store ? "store" : "take", out int2 goalTile) != null && math.all(goalTile == memory.tile);
        if (!store)
            return TakeRow(world, player, currentKey, memory, it, g.count, moved, directNamed || memory.openedUnix == 0, blocks, out _, g.slot, exactSlot: g.slot >= 0);
        int left = AIBaseStockTake.ErrandStoreLeft(g.count, moved);
        if (left == 0) return null;
        return StoreRow(world, player, currentKey, memory, it, g.slot < 0 ? -1 : g.slot, math.max(0, left), g.keep, directNamed || allowStaleOutOfViewFull, blocks, out _);
    }

    private static List<Item> StoreItems(World world, Entity player)
    {
        var items = new List<Item>();
        if (!Readable(world, player)) return items;
        foreach (int slot in AIInventory.StoreCarriedSlots(world, player))
            if (AIInventory.Read(world, player, slot, out var value) && value.objectID != ObjectID.None)
                items.Add(new Item { source = player, slot = slot, value = value });
        return items;
    }

    // The carried slots of an item in the order StoreRow puts them (slot -1: every slot of it).
    internal static List<StackPart> StoreParts(World world, Entity player, ObjectID item, int slot = -1)
    {
        var parts = new List<StackPart>();
        foreach (var i in StoreItems(world, player))
            if (i.value.objectID == item && AIInventory.IsCarried(world, player, i.slot) && (slot == -1 || i.slot == slot))
                parts.Add(new StackPart { Key = AIInventory.KeyOf(i.value), N = AIInventory.Quantity(i.value) });
        return parts;
    }

    private static AICandidate StoreRow(World world, Entity player, string currentKey, AIBase.ChestMem memory, ObjectID item, int slot,
        int left, int keep, bool confirmedOnly, ChestBlocks blocks, out ChestBlock block)
    {
        var carried = StoreItems(world, player).Find(i => i.value.objectID == item && AIInventory.IsCarried(world, player, i.slot) && (slot == -1 || i.slot == slot));
        int quantity = carried == null ? 0 : AIInventory.Quantity(carried.value);
        int count = AIInventoryRules.MoveCount(keep < 0 ? quantity : AIInventory.Available(world, player, item), quantity, left, keep);
        var visible = AIInventory.MenuVisibleChest(world, player, memory);
        int room = 0;
        AICandidate leaf = null;
        if (carried == null || count <= 0) block = new ChestBlock(StepWhy.NoItem, carried == null ? "보관할 물품이 가방에 없음" : "남길 수량을 빼면 보관할 물품 없음");
        else if (visible != Entity.Null && !AIInventory.TryChestRoom(world, visible, carried.value, out room)) block = ChestBlock.Unknown("상자 칸을 읽지 못함");
        else if (visible != Entity.Null ? room < count : OutOfViewStoreFull(memory, carried.value, AIInventory.Info(carried.value)?.isStackable == true, confirmedOnly))
            block = new ChestBlock(StepWhy.NoChestRoom, $"{count}개를 넣을 상자 공간 부족");
        else
        {
            var frame = new AIInventoryMenuFrame { hasChest = true, chestId = memory.id, chestTile = memory.tile, slot = carried.slot, before = carried.value };
            leaf = ErrandLeaf(world, player, frame, "errand_store", item, count, out block);
        }
        return FinishRow(leaf, currentKey, memory, item, visible, -1, -1, blocks, ref block);
    }

    private static AICandidate TakeRow(World world, Entity player, string currentKey, AIBase.ChestMem memory, ObjectID item,
        int want, int moved, bool allowUnopened, ChestBlocks blocks, out ChestBlock block,
        int slot = -1, int variation = -1, int dur = -1, int? allowed = null, bool exactSlot = false, bool ignoreNoWay = false)
    {
        int seen = TakeStock(world, player, memory, item, out var visible);
        bool confirmed = visible != Entity.Null || AIBaseStockTake.ConfirmedTable(memory.fromTable, memory.tableFresh, memory.openedUnix);
        int inChest = seen;
        if (exactSlot && visible != Entity.Null && (inChest < 0 || !AIInventory.TryTakeSlot(world, visible, slot, item, out seen))) seen = -1;
        int unseen = seen <= 0 ? AIBaseStockTake.UnseenNamedTakeCount(allowUnopened, confirmed, want, moved) : -1;
        int count = unseen >= 0 ? unseen : AIBaseStockTake.ErrandTakeCount(true, want, moved, seen);
        int mine = -1;
        AICandidate leaf = null;
        if (seen < 0 && unseen < 0) block = ChestBlock.Unknown(visible == Entity.Null ? "상자 내용 미확인" : "상자 내용을 읽지 못함");
        else if (seen == 0 && unseen < 0) block = new ChestBlock(StepWhy.NotInChest, exactSlot ? $"지정한 상자 {slot}번 칸에 {item} 없음" : "꺼낼 품목 없음");
        else if (count <= 0) block = ChestBlock.Unknown("요청 잔량 없음");
        else
        {
            int stock = unseen >= 0 ? count : inChest;
            int cap = allowed ?? AIInventory.ShareTakeCap(memory.tile, item, stock, stock, record: !_probeNoRoute && blocks != null, ignoreNoWay: ignoreNoWay);
            count = math.min(cap, count);
            if (unseen < 0) mine = math.min(cap, seen);
            if (count <= 0) block = !ignoreNoWay && AIChestStock.NoWayAt(memory.tile.x, memory.tile.y) && AIInventory.TakeRouteLimited(item)
                ? new ChestBlock(StepWhy.ChestNoWay, "가는 길이 막혀 꺼낼 수 없음", true)
                : new ChestBlock(StepWhy.ShareShort, "꺼낼 내 몫 부족");
            else if (!AIInventory.CarriedHasRoomForTake(world, player, item, visible, variation, slot))
                block = new ChestBlock(StepWhy.BagNoRoom, AIInventory.BagRoomWords);
            else
            {
                var frame = new AIInventoryMenuFrame { hasChest = true, chestId = memory.id, chestTile = memory.tile, errandSlot = slot,
                    errandVariation = variation, errandDur = dur, errandExactSlot = exactSlot,
                    unconfirmedNamed = !confirmed && allowUnopened || exactSlot && visible == Entity.Null };
                leaf = ErrandLeaf(world, player, frame, "errand_take", item, count, out block);
                if (exactSlot && leaf != null) leaf.inventory.errandRemembered = visible == Entity.Null ? -1 : seen;
            }
        }
        return FinishRow(leaf, currentKey, memory, item, visible, unseen >= 0 || exactSlot && visible == Entity.Null ? -1 : seen, mine, blocks, ref block);
    }

    private static AICandidate FinishRow(AICandidate leaf, string currentKey, AIBase.ChestMem memory, ObjectID item, Entity visible,
        int seen, int mine, ChestBlocks blocks, ref ChestBlock block)
    {
        if (leaf != null && (leaf.key == currentKey || blocks != null && !leaf.progress)) { leaf = null; block = ChestBlock.Unknown(); }
        blocks?.Note(memory.tile.x, memory.tile.y, item.ToString(), seen, mine, memory.openedUnix, visible != Entity.Null, block, memory.fromTable && memory.tableFresh);
        return leaf;
    }
}
