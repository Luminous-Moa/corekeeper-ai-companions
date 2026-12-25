// 상자분류정리 K5 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 4-1 ~ 4-4 · 3-7 · 7-2 K5): the game side of 'every deposit and
// store follows the roles'. The rules are Core (AIChestSort.Expand / RoleRank / RouteText, Core/AIStoreRoute.cs); this file reads the facts —
// the base a where points at, the table's rows and the roles (AIChestSortBase · RolesFor), the bag's storable rows — and gives them to the
// rules. Everything returns 'as before' (null / false / true) unless AITestSwitches.ChestSortActive, the base is the main base (SortScope
// Full, N6 (가): an outpost as named) and, for the roled picks, its table is Live and its roles are made (HEAD 결정: before that the old way).
//   RoledDepositIn     4-1: DepositChestIn's one added line — the deposit / tidy / smelt-output chest by the roles (rank 0..5, keep never)
//   ChestStoredRole    4-2 rank 3 (review-k12 B3): a confirmed store into a spare makes it the item's group's next chest (NoteStored's line)
//   StoreScope / StoreRouteExpand / StoreRouteAgain / RouteStepRoomOk / CodeStoreRepick  4-3-2: the plan side's facts (AIPlanner.StoreRoute)
//   HostStoreRoute / HostStoreBound / HostStoreNext  4-3-3 (N5, 재검수 B'5): the host's /ai goal 보관 <item> to its role chest, the rest after (a
//                      chest named: as asked; an area: its chests only)
//   StoreRoledChests   4-3-3: the host's /ai goal 보관 with no item — every item to its role chest first (ScriptChestErrand);
//                      StoreRoledChestsFor: the same for a goal's where (an area: the chests inside it only)
//   SortFullAt / PrepStoreOk / QuickStackOff  3-7 1 · 4 and 4-3-4: no 'any chest' line into a sorted base (direct store, walk to a
//                      remembered chest, the three quick stacks)
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    // ---------------------------------------------------------------- the facts of one base (read again only when the table changed)
    // Rows are copied and roles synced again only when the base stock table version changed (every read, its times, and Stale)
    // and either fresh is requested or RoledMinMs passed since the last copy; SaveRoles drops the copy immediately.
    // Only while active (the callers check) — off, nothing here runs
    public const long RoledMinMs = 1000;
    public static int ChestRolesVer { get; private set; }
    private static readonly Dictionary<string, (List<SortChest> rows, ChestRoleTable roles, bool live, int ver, long ms)> _roledAt = new Dictionary<string, (List<SortChest>, ChestRoleTable, bool, int, long)>(StringComparer.Ordinal);
    // the base's table rows, whether they are Live (read, not stale, every row Live) and its roles (null while not Live / not Full)
    // fresh: non-frame callers bypass the 1 s reuse window whenever the stock table version moved (same version still reuses without copying)
    private static (List<SortChest> rows, ChestRoleTable roles, bool live) RoledFacts(World server, ShareBase b, bool fresh = false)
    {
        string id = b.Id ?? ""; int ver = AIChestSortBase.TableVer(); long now = NowMs;
        if (_roledAt.TryGetValue(id, out var e) && AIStoreRoute.FactsFresh(e.ver, ver, e.ms, now, fresh ? 0 : RoledMinMs)) return (e.rows, e.roles, e.live);
        var rows = AIChestSortBase.Rows(id, out bool live);
        if (live) foreach (var c in rows) if (c == null || !c.Live) { live = false; break; }
        var roles = live && ScopeOfBase(b) == ChestSortScope.Full ? RolesFor(server, b, rows, true) : null;
        _roledAt[id] = (rows, roles, live, ver, now);
        ChestRolesVer++;
        return (rows, roles, live);
    }
    // the roles changed (SaveRoles): the next read copies again
    private static void RoledDrop() { _roledAt.Clear(); ChestRolesVer++; }
    // the roled picks apply in base b: active, Full, the table Live, the roles made (k ≥ 2)
    private static bool RoledOn(World server, ShareBase b, out List<SortChest> rows, out ChestRoleTable roles, bool fresh = false)
    {
        rows = null; roles = null;
        if (!AITestSwitches.ChestSortActive || server == null || ScopeOfBase(b) != ChestSortScope.Full) return false;
        var f = RoledFacts(server, b, fresh);
        rows = f.rows; roles = f.roles;
        return f.live && roles != null && roles.Assigned && roles.Roled;
    }

    // ---------------------------------------------------------------- 4-1 the deposit chest
    // DepositChestIn's added line: true when the roles decide (pick: the chest, null = none — the item stays in the bag); false: the old pick
    // below it as it was. The same rank: the old rule (nearer, Remembered, more free, key) within the failure memory's order (PickByWay: a
    // chest that failed lately after the others, never left out); a way known (ErrandRoute, MaxPlans plans as the old).
    private static readonly HashSet<string> _overSaid = new HashSet<string>(StringComparer.Ordinal);
    private static bool RoledDepositIn(World server, Entity player, ObjectID item, float fromX, float fromY, ShareBase b, List<ShareChestSpot> spots, Dictionary<ShareChestSpot, AIBase.ChestMem> mem, out ShareChestSpot pick, List<ShareChestSpot> order = null, bool fresh = false, AITunnel.MaterialPlans materialPlans = null, int maxRank = 2, Action<bool> onRankSkipped = null, Action<ShareChestSpot> full = null, Action<ShareChestSpot, string> noWay = null, Func<int, int, bool> inBaseOverride = null)
    {
        pick = null;
        if (!AITestSwitches.ChestSortActive) return false;
        try
        {
            if (!RoledOn(server, b, out var rows, out var roles, fresh)) return false;
            int g = item == ObjectID.None ? 0 : AIChestSortFacts.Group(server, item), stack = StackOf(item); string name = item.ToString();
            int rank = -1;
            Func<int, int, bool> inBase = inBaseOverride ?? ((x, y) => AIChestSortBase.InBase(b, x, y));
            pick = PickByWay(server, player, spots, mem, s => AIStoreRoute.DepositChestRoled(s, inBase, fromX, fromY, stack, rows, roles, g, name, out rank, full), order, materialPlans, maxRank, onRankSkipped, noWay);
            if (order != null) return true;   // the order only: nothing logged or said
            var row = pick == null ? null : AIStoreRoute.RowAt(rows, pick.X, pick.Y);
            var role = row == null ? ChestRoleFact.None : roles.RoleOf(row.Key);
            LogChest("deposit:" + name, $"SHARE-SORT {AIAgent.Cur.Name}: deposit {name} ({ChestGroup.Short(g)}) → {(pick == null ? "none (the bag keeps it)" : $"{pick.Key} {role.Text} rank {rank}")}");
            // 4-2: past g's chests, its spares and pair → one event per base and group until g's own chests take it again
            string k = (b.Id ?? "") + "|" + g;
            if (pick != null && g >= 1 && rank >= 4) { if (_overSaid.Add(k)) AIPlanner.AddEventRecord(EventRecord.StorageDepositOverflow(g, name, pick.X, pick.Y, role), force: true); }
            else if (pick != null && g >= 1) _overSaid.Remove(k);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: roled deposit chest failed (the old pick)", e); pick = null; return false; }
    }

    // 4-2 rank 3 · review-k12 B3: a store confirmed into a spare of the sorted base (NoteStored: every confirmed store of a member) makes it
    // that item's group's next chest — saved only now the put is seen (Expand's RoleChanges are only its plan)
    private static void ChestStoredRole(World world, int x, int y, ObjectID item, int n)
    {
        if (!AITestSwitches.ChestSortActive || n <= 0 || item == ObjectID.None) return;
        try
        {
            if (!AIChestSortBase.BaseAt(x, y, out var b) || !RoledOn(world, b, out var rows, out var roles, fresh: true)) return;
            var row = AIStoreRoute.RowAt(rows, x, y);
            int g = AIChestSortFacts.Group(world, item);
            if (row == null || g < 1 || !roles.Seen.Contains(row.Key) || roles.Keep(row.Key) || !roles.Spare(row.Key)) return;   // Seen: a chest the ledger has not taken in gets no role yet
            if (AIChestSort.TakeSpare(roles, row.Key, g, Unix))
            { AIPlayerSpikeMod.Log($"CHEST-ROLES {b.Id}: {row.Key} → {roles.Label(row.Key)} ({item} {n} put into the spare)"); _rolesDirty = true; SaveRoles(); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: stored role failed", e); }
    }

    // ---------------------------------------------------------------- 4-3 the store steps
    // the base a store's where points at: chest:x,y → that tile's base, an area → the base of a chest I know in it, the main base's first
    // (none outside every base); base / base:area → the main base; none → the base I stand in, else the main base
    internal static bool StoreBase(World server, Entity player, string where, out ShareBase b)
    {
        b = default;
        if (string.IsNullOrEmpty(where) || where == "null")
        {
            float3 p = AIBody.Pos(server, player);
            if (AIChestSortBase.BaseAt(p.x, p.z, out b)) return true;
            b = AIShareBases.Main(SharedBases()); return !string.IsNullOrEmpty(b.Id);
        }
        if (AIInventory.IsBaseWhere(where)) { b = AIShareBases.Main(SharedBases()); return !string.IsNullOrEmpty(b.Id); }
        // 기지 선택 (AIBasePick): base:main → the main base; base:tile:x,y → that outpost itself (검수 사소 3: not the base its tile falls
        // in — an outpost tile inside the main base's range would read as the main base and the plan's store step unfold its role route)
        if (AIBasePick.Parse(where, out bool pickMain, out int px, out int py))
        {
            if (pickMain) { b = AIShareBases.Main(SharedBases()); return !string.IsNullOrEmpty(b.Id); }
            foreach (var sb in SharedBases()) if (!sb.Main && sb.X == px && sb.Y == py) { b = sb; return true; }
            return false;
        }
        if (AIChestAreas.IsArea(where))
        {
            bool found = false;
            foreach (var c in AIBase.KnownChests())
                if (!(found && b.Main) && AIChestAreas.Holds(where, c.tile) && AIChestSortBase.BaseAt(c.tile.x, c.tile.y, out var at) && (!found || at.Main)) { b = at; found = true; }
            return found;
        }
        return AIPlanCode.TileOf(where, out int x, out int y) && AIChestSortBase.BaseAt(x, y, out b);
    }
    // 8-1 27: the scope a store's where points at (None when off / outside every base)
    internal static ChestSortScope StoreScope(World server, Entity player, string where)
    {
        if (!AITestSwitches.ChestSortActive) return ChestSortScope.None;
        try { return StoreBase(server, player, where, out var b) ? ScopeOfBase(b) : ChestSortScope.None; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: store scope failed (as named)", e); return ChestSortScope.None; }
    }
    // 검수 review-k5 F2: an item word as the goal path reads it (AIBrain.TryItemPublic: the ObjectID name, any case, the other names) → the
    // ObjectID name the bag rows carry; null: not an item
    internal static string StoreItemName(string word) => !string.IsNullOrEmpty(word) && AIBrain.TryItemPublic(word, out ObjectID id, out _) && id != ObjectID.None ? id.ToString() : null;
    // a store naming both an item and a bag slot, that slot not holding the item now
    internal static bool StoreSlotLacksItem(World server, Entity player, PlanStep st)
        => st.Do == "store" && st.Slot >= 0 && StoreItemName(st.Item) is string item && !(AIInventory.Read(server, player, st.Slot, out var x) && x.objectID.ToString() == item);
    // 검수 review2 B'3: what a store may put — one row per bag slot (a slot named: that slot; an item named: its slots, food too; none: what
    // AIBase.Storable stores), with its group and stack size
    internal static List<StoreItem> StoreItemsNow(World server, Entity player, StoreAsk ask)
    {
        var l = new List<StoreItem>();
        void Add(int slot)
        {
            if (!AIInventory.Read(server, player, slot, out var x) || x.objectID == ObjectID.None) return;
            var f = AIChestSortFacts.Read(server, x.objectID); int n = AIInventory.Quantity(x);
            l.Add(new StoreItem { Item = x.objectID.ToString(), N = n, Stack = f.Stack, Group = AIChestSort.Group(f), Slot = slot, Parts = new List<StackPart> { new StackPart { Key = AIInventory.KeyOf(x), N = n } } });
        }
        if (ask == null) return l;
        ObjectID filter = ObjectID.None;
        if (!string.IsNullOrEmpty(ask.Item) && !AIBrain.TryItemPublic(ask.Item, out filter, out _)) return l;   // F2: the goal path's reading
        if (ask.Slot >= 0)   // a slot holding another item than the one asked gives nothing
        {
            if (filter == ObjectID.None || AIInventory.Read(server, player, ask.Slot, out var held) && held.objectID == filter) Add(ask.Slot);
            return l;
        }
        foreach (var (slot, _, _) in AIBase.Storable(server, player, filter)) Add(slot);
        return l;
    }
    // 4-3-2 2: a store step (an LLM step, or a route step expanded again: moved = what it put) into role chests — null: not the sorted base
    // (an outpost, outside every base, off: as named). The result's Next says what the gate does (Run / OldPath / Blocked / Done)
    // avoid: a chest left out this time (a route step just blocked there — no way known, or its room was not as the table said)
    // asked: the where of the step a route step came from (null: st's own) — an area: only the chests in it
    internal static ExpandResult StoreRouteExpand(World server, Entity player, PlanStep st, int moved, out StoreAsk ask, string avoid = null, ICollection<string> avoidedChests = null, string asked = null)
    {
        ask = null;
        if (!AITestSwitches.ChestSortActive || st == null || server == null) return null;
        if (!StoreBase(server, player, st.Where, out var b) || ScopeOfBase(b) != ChestSortScope.Full) return null;
        // 검수 review-k5 F2: the item read as the goal path reads it (TryItemPublic: case, other names) — one not read: as named (the goal says why)
        if (!string.IsNullOrEmpty(st.Item) && st.Item != "null" && st.Item != "none" && StoreItemName(st.Item) == null) return null;
        var f = RoledFacts(server, b, fresh: true);
        ask = AIStoreRoute.AskOf(st, moved, StoreItemName);
        if (ask == null) return new ExpandResult { Status = ExpandStatus.NothingToStore };
        return ExpandIn(server, player, asked ?? st.Where, ask, StoreItemsNow(server, player, ask), f, avoid, avoidedChests);
    }
    // the expansion over the base's rows less the avoided chests, an area named: its chests only
    private static ExpandResult ExpandIn(World server, Entity player, string asked, StoreAsk ask, List<StoreItem> items, (List<SortChest> rows, ChestRoleTable roles, bool live) f, string avoid, ICollection<string> avoidedChests)
    {
        var within = AIChestAreas.TilesOf(asked);
        var rows = AIStoreRoute.FilterAvoided(f.rows, avoid, avoidedChests, within);
        float3 p = AIBody.Pos(server, player);
        var r = AIChestSort.Expand(ask, items, rows, f.roles, f.live, p.x, p.z, (cx, cy) => AIWayLayer.Memory.ChestRank(new int2(cx, cy)));
        r.InArea = within != null;
        return r;
    }
    // Expands remaining capped/overflow items into the same base while preserving avoided chests and way-rank ordering.
    internal static ExpandResult StoreRouteAgain(World server, Entity player, StoreRouteOrigin o, ExpandResult last)
    {
        if (!AITestSwitches.ChestSortActive || o?.Step == null || !AIStoreRoute.HasMore(last)) return null;
        if (!StoreBase(server, player, o.Step.Where, out var b) || ScopeOfBase(b) != ChestSortScope.Full) return null;
        var f = RoledFacts(server, b, fresh: true);
        var bag = StoreItemsNow(server, player, new StoreAsk { Item = o.Ask?.Item, Slot = o.Ask?.Slot ?? -1 });
        var items = AIStoreRoute.AgainItems(last, bag, o.Ask);
        if (items.Count == 0) return null;
        return ExpandIn(server, player, o.Step.Where, new StoreAsk(), items, f, null, o.AvoidedChests);
    }
    // 4-3-2 3 (8-1 28): a route step's chest still takes what it puts (true when the table is not Live now: the step as planned)
    internal static bool RouteStepRoomOk(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null || !Enum.TryParse(st.Item ?? "", out ObjectID id)) return true;
        try
        {
            if (!StoreBase(server, player, st.Where, out var b)) return true;
            var f = RoledFacts(server, b, fresh: true); if (!f.live) return true;
            int need = st.Count > 0 ? st.Count : AIInventory.Available(server, player, id) - Math.Max(0, st.Keep);
            if (need <= 0) return true;   // nothing to put: it ends at once as done
            return AIStoreRoute.RoomFor(f.rows, st.Where, st.Item, AIChestSortFacts.Read(server, id).Stack, need, AIInventoryMenu.StoreParts(server, player, id, st.Slot), new StackKey((int)id));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: route step room check failed (as planned)", e); return true; }
    }
    // The chest a code store step about to start goes to when its own is full, gone from the table or has a failure-memory rank > 0 (null: its
    // own). count: the step's, or what the chest takes when that is less than what is to be put.
    internal static string CodeStoreRepick(World server, Entity player, PlanStep st, out int count, out bool skipNoAlt, out StepWhy skipWhy, bool tidyOnly = false)
    {
        count = st?.Count ?? 0;
        skipNoAlt = false;
        skipWhy = StepWhy.None;
        if (!AITestSwitches.ChestSortActive || st == null || st.Do != "store" || !AIPlanCode.TileOf(st.Where, out int x, out int y) || !Enum.TryParse(st.Item ?? "", out ObjectID id)) return null;
        try
        {
            ShareBase b;
            if (tidyOnly)
            {
                b = AIShareBases.Main(SharedBases());
                if (string.IsNullOrEmpty(b.Id)) return null;
            }
            else if (!AIChestSortBase.BaseAt(x, y, out b)) return null;
            bool wayBlocked = AIWayLayer.Memory.ChestRank(new int2(x, y)) > 0;
            bool roledOn = RoledOn(server, b, out var rows, out _, fresh: true);
            bool chestMissing = roledOn && AIStoreRoute.RowAt(rows, x, y) == null;
            int room = roledOn ? AIStoreRoute.RoomOf(rows, st.Where, st.Item, AIChestSortFacts.Read(server, id).Stack, AIInventoryMenu.StoreParts(server, player, id, st.Slot), new StackKey((int)id)) : int.MaxValue;
            bool roomOk = room > 0;
            string key = null;
            if (wayBlocked || !roomOk)
            {
                float3 p = AIBody.Pos(server, player);
                int maxRank = wayBlocked && (!tidyOnly || roomOk) ? 0 : 2;
                var spot = DepositChestInInternal(server, player, id, p.x, p.z, b, maxRank: maxRank, mainOwnedOnly: tidyOnly);
                if (spot != null && spot.Key != st.Where) { key = spot.Key; room = DepositRoom(spot, id); }
                else
                {
                    if (!roomOk) { skipNoAlt = true; skipWhy = chestMissing ? StepWhy.ChestUnknown : StepWhy.NoChestRoom; }
                    else if (wayBlocked && !tidyOnly) { skipNoAlt = true; skipWhy = StepWhy.ChestNoWay; }
                    if (skipNoAlt) return null;
                }
            }
            int need = AIInventory.Available(server, player, id) - Math.Max(0, st.Keep);
            if (st.Count > 0) need = Math.Min(need, st.Count);
            if (room < need) count = room;
            return key;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: code store re-pick failed (as planned)", e); return null; }
    }

    // 4-3-5: the 'no chest takes it' line (the items' group, how old the base's table is)
    internal static string StoreNoRoomText(World server, Entity player, ExpandResult r, bool host, string where)
        => AIStoreRoute.NoRoomText(r, it => GroupOfName(server, it), host, StoreTableAge(server, player, where));
    // how long ago the base table of a store's where was read (None: not known) — the no-room line's and N3's held words' (AIOwedStore.TableFullWords)
    internal static ChestTableAge StoreTableAge(World server, Entity player, string where)
    {
        try { if (StoreBase(server, player, where, out var b)) return AIChestSortBase.TableAge(b.Id, NowMs); } catch { }
        return ChestTableAge.None;
    }

    // ---------------------------------------------------------------- 4-3-3 the host's store goal (N5 · 재검수 B'5)
    private sealed class HostStore { public AIGoal Goal; public ExpandResult R; public readonly List<RouteStep> Next = new List<RouteStep>(); public int Last; public ObjectID Item; public int Slot = -1; }
    private static readonly Dictionary<string, HostStore> _hostStore = new Dictionary<string, HostStore>(StringComparer.Ordinal);
    // /ai goal 보관 <item> [count] [keep] [where] (AIGoals, before its SetGoal): the where becomes the first role chest, the count its share; the
    // shares after it follow when that goal is done (HostStoreNext). false: no goal (no chest takes it — the reply and the event said so)
    // owedRouted (merge-bs): N3 set the destination to a base chest (another's share) — no room by the table holds it as N3 does
    public static bool HostStoreRoute(World server, Entity player, ObjectID item, ref int n, ref int keep, int slot, ref string destination, bool owedRouted = false)
    {
        string me = AIAgent.Cur?.Name ?? "";
        _hostStore.Remove(me);
        if (!AITestSwitches.ChestSortActive || !owedRouted && AIChestAreas.NamesChest(destination)) return true;   // a chest named: as asked
        try
        {
            var r = StoreRouteExpand(server, player, new PlanStep("store", item.ToString(), n, destination, keep, slot), 0, out _);
            if (r == null) return true;   // an outpost / outside every base: as named (2-4)
            var next = r.Next;
            AIPlayerSpikeMod.Log($"STORE-ROUTE {me}: host store {item} {(n > 0 ? n.ToString() : "")} {destination}: {(next == ExpandNext.Run ? string.Join(", ", r.Steps.ConvertAll(s => $"{s.Item} {s.Count}{(s.Keep >= 0 ? " keep " + s.Keep : "")}→{s.Label} {s.X},{s.Y}")) : r.Why)}");
            if (next == ExpandNext.Blocked && owedRouted) { AIPlayerSpikeMod.Reply("보관: " + OwedHostBlocked(server, player, item, n, keep, slot, r, destination)); return false; }   // merge-bs (HEAD 결정): held, the owed stays
            if (next == ExpandNext.Blocked)
            {
                var snap = StoreNoRoomSnap.From(r, it => GroupOfName(server, it), true, StoreTableAge(server, player, destination));
                string why = AIStoreRoute.FormatNoRoom(snap);
                AIPlanner.AddEventRecord(EventRecord.StorageStoreNoRoom(snap, "host"), force: true);
                AIPlanner.NoteChestHostEvent();
                AIPlayerSpikeMod.Reply($"AI 목표 안 걸음: {why.Substring("store: ".Length)}", ChatKind.Status);
                return false;
            }
            if (next != ExpandNext.Run) return true;   // the old path (table not read, no roles), nothing to put: as asked
            AIStoreRoute.HostGoalOf(r.Steps[0], r.Steps.Count == 1, out destination, out n, out keep);
            var h = new HostStore { R = r, Item = item, Slot = slot };
            h.Next.AddRange(AIStoreRoute.HostNext(r));
            _hostStore[me] = h;
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: host store route failed (as asked)", e); _hostStore.Remove(me); return true; }
    }
    // the goal HostStoreRoute's words were set as (AIGoals right after its SetGoal; the next share's goal too)
    public static void HostStoreBound(AIGoal g)
    {
        if (!AITestSwitches.ChestSortActive || g == null) return;
        if (_hostStore.TryGetValue(AIAgent.Cur?.Name ?? "", out var h) && h.Goal == null) h.Goal = g;
    }
    // a host goal ended (AIPlanner.OnGoalEnded): ours and done with a share left → that share's goal (true); else its line once (the event,
    // '호스트 요청') and false — the end goes on as before (goal_done and the report once, at the last)
    internal static bool HostStoreNext(string goalText, bool done, out ObjectID item, out string where, out int count, out int keep, out int slot)
    {
        item = ObjectID.None; where = ""; count = 0; keep = -1; slot = -1;
        if (!AITestSwitches.ChestSortActive) return false;
        string me = AIAgent.Cur?.Name ?? "";
        if (!_hostStore.TryGetValue(me, out var h) || h.Goal == null || h.Goal.Text != goalText) return false;
        if (done && AIInventory.Delivered(h.Goal) && h.Next.Count > 0)
        {
            var s = h.Next[0]; h.Next.RemoveAt(0); h.Last++;
            bool last = ReferenceEquals(s, h.R.Steps[h.R.Steps.Count - 1]);
            AIStoreRoute.HostGoalOf(s, last, out where, out count, out keep);
            item = h.Item; slot = h.Slot; h.Goal = null;
            return true;
        }
        _hostStore.Remove(me);
        var snap = AIChestSort.StoreRouteSnap.From(new List<ExpandResult> { h.R });
        if (!snap.IsEmpty) { AIPlanner.AddEventRecord(EventRecord.StorageStoreRouted(true, snap, "host"), force: true); AIPlanner.NoteChestHostEvent(); }
        return false;
    }
    // /ai goal 보관 with no item (ScriptChestErrand, where none): every storable item's role chest first — true when the roles decide (picks:
    // the chests with a known way, in the bag's order; none: no row — the chest path's other lines are off here, 3-7); false: as before
    public static bool StoreRoledChests(World world, Entity player, List<ObjectID> items, out List<(AIBase.ChestMem m, ObjectID it)> picks, ChestBlocks blocks = null)
        => StoreRoledChestsOf(world, player, items, "", out picks, blocks);
    // 상자-후보-기지밖 ⑥ (2026-11-26, 사용자 결정 "본 기지로 가게 고쳐줘"): the same picks in the main base — for a store naming no place when
    // the base I stand in does not decide (an unsorted outpost) and none of its chests takes the bag (full / no way): the main base's role
    // chests next (live ⑥: Fiber ended '넣을 상자 없음' at a full outpost with room at the main base). false: the main base does not decide either
    public static bool StoreRoledChestsMain(World world, Entity player, List<ObjectID> items, out List<(AIBase.ChestMem m, ObjectID it)> picks, ChestBlocks blocks = null)
        => StoreRoledChestsOf(world, player, items, "base", out picks, blocks);
    // The picks for a store goal's where: an area named — of that area's base, the chests inside the area only; the base words — the main
    // base; else the base I stand in. false: the roles do not decide there
    public static bool StoreRoledChestsFor(World world, Entity player, string where, List<ObjectID> items, out List<(AIBase.ChestMem m, ObjectID it)> picks, ChestBlocks blocks = null)
    {
        var within = AIChestAreas.TilesOf(where);
        if (within != null) return StoreRoledChestsOf(world, player, items, where, out picks, blocks, within);
        return AIInventory.IsBaseWhere(where) ? StoreRoledChestsMain(world, player, items, out picks, blocks) : StoreRoledChests(world, player, items, out picks, blocks);
    }
    // within: the only tiles a chest may be at (null: any of the base's)
    private static bool StoreRoledChestsOf(World world, Entity player, List<ObjectID> items, string where, out List<(AIBase.ChestMem m, ObjectID it)> picks, ChestBlocks blocks = null, Func<int, int, bool> within = null)
    {
        picks = new List<(AIBase.ChestMem, ObjectID)>();
        if (!AITestSwitches.ChestSortActive || items == null) return false;
        try
        {
            if (!StoreBase(world, player, where, out var b) || !RoledOn(world, b, out _, out _, fresh: false)) return false;
            float3 p = AIBody.Pos(world, player);
            foreach (var it in items)
            {
                var spot = DepositChestInInternal(world, player, it, p.x, p.z, b, fresh: false, blocks: blocks, within: within);
                if (spot == null) continue;
                var m = AIBase.KnownChests().Find(c => c.tile.x == spot.X && c.tile.y == spot.Y);
                if (m != null) picks.Add((m, it));
            }
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: store-all role chests failed (as before)", e); return false; }
    }

    // ---------------------------------------------------------------- 3-7 1 · 4 and 4-3-4: no 'any chest' line into the sorted base
    // the tile is in the sorted base now (active, Full, its table Live, roles made)
    internal static bool SortFullAt(World server, int x, int y)
    {
        if (!AITestSwitches.ChestSortActive) return false;
        try { return AIChestSortBase.BaseAt(x, y, out var b) && RoledOn(server, b, out _, out _, fresh: false); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sorted base check failed (as before)", e); return false; }
    }
    // 3-7 1 · 4: the store goal's chest path may offer a direct store / a walk to this chest (true: as before)
    public static bool PrepStoreOk(World server, int x, int y) => !SortFullAt(server, x, y);
    // 4-3-4: no quick stack (nearby / the opened chest / the chest errand) into a chest of the sorted base — a game request that cannot send
    // each item to its own chest (true: not offered)
    public static bool QuickStackOff(World world, IList<Entity> chests)
    {
        if (!AITestSwitches.ChestSortActive || chests == null) return false;
        foreach (var c in chests) if (ChestKey(world, c, out _, out int x, out int y) && SortFullAt(world, x, y)) return true;
        return false;
    }

    // the world was left (ChestSortClear's line): the frame cache, the said overflows, the host stores
    private static void StoreRouteClear() { _roledAt.Clear(); ChestRolesVer++; _overSaid.Clear(); _hostStore.Clear(); }
}
