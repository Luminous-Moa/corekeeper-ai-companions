// Confirmations, carried shares and the deposit steps that settle them.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIShare
{
    // 커밋 6: an owed entry no higher than the bag holds of it (what is not in the bag cannot be deposited; a store elsewhere or a
    // use took it) — the ledger otherwise never shrinks but by a confirmed store
    private static void CapOwed(World server, Entity player, string me)
    {
        try
        {
            var items = new HashSet<string>(StringComparer.Ordinal); foreach (var o in Registry.Owed(me)) items.Add(o.Item);
            foreach (var it in items)
            {
                if (!Enum.TryParse(it, out ObjectID id)) continue;
                int bag = AIInventory.Available(server, player, id), cut = Registry.CapOwed(me, it, bag);
                if (cut > 0) AIPlayerSpikeMod.Log($"SHARE {me}: owed {it} cut by {cut} to the bag's {bag} (no longer carried)");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: owed cap failed", e); }
    }
    // 검수 impl-2 B-1: a deposit step my plan passed with no store of it confirmed (passed over softly: the chest full, no way) lets
    // my surplus of that item go — it is not put at the next plan's front again and again; another's share stays owed
    private static void DepositsPassed(AIPlanQueue st, string me, long ms)
    {
        try
        {
            var m = M; if (m.Deposits.Watch.Count == 0) return;
            var steps = st.Keeps ? st.KeepsSteps() : new List<PlanStep>();   // a held plan's deposit steps are still ahead
            foreach (var it in m.Deposits.Watch.Resolve(o => o is PlanStep s ? steps.IndexOf(s) : -1, st.Keeps ? st.KeepsIndex : int.MaxValue, ms))
            {
                DeferDepositFailed(it);   // 상자분류정리 D-S1 (review-ds1 C4): a carried item's deposit step passed with nothing stored (off: nothing)
                int n = Registry.DropSurplus(me, it);
                if (n > 0) AIPlayerSpikeMod.Log($"SHARE {me}: surplus {it} {n} let go from the owed ledger — its deposit step was passed with nothing stored (stays in the bag)");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: deposit watch failed", e); }
    }

    internal static string OwedText(string member) => AIShareBoard.OwedText(Registry.OwedSummed(member));

    // 2-2 · I7: n of item came out of a station beyond my share (a take that finished the step) or had to come out (clear) — owed at
    // once: the owners (DepositOwners: a clear gives the others' backed share there back first), the rest surplus. The words
    // "CopperBar 4(Claude 3·남는 것 1)", or "" when nothing.
    public static OwedBatchSnap NoteOwed(string item, int n, string where, string toChest, bool clear)
    {
        if (n <= 0 || string.IsNullOrEmpty(item)) return null;
        string me = AIAgent.Cur.Name; long ms = NowMs;
        var parts = new List<OwedPartSnap>();
        RecordPublicOwed(me, item, n, where, toChest, clear, ms, parts);
        var batch = new OwedBatchSnap(item, n, parts);
        AIPlayerSpikeMod.Log($"SHARE {me}: owed {AISmeltRules.FormatOwedBatch(batch)} from {where}{(string.IsNullOrEmpty(toChest) ? "" : " → " + toChest)}");
        return batch;
    }
    private static void RecordPublicOwed(string me, string item, int n, string where, string toChest, bool clear, long ms, List<OwedPartSnap> parts)
    {
        var owners = Registry.DepositOwners(me, item, n, where, clear);
        foreach (var (who, k) in owners)
        {
            Registry.AddOwed(me, item, k, who, toChest ?? "", clear ? $"{where} 칸을 비워 꺼냄" : $"{where}에서 내 몫 밖으로 꺼냄", ms, from: where);
            parts.Add(new OwedPartSnap(who, k, moved: false, surplus: who == ""));
        }
    }

    // 5-4 (R3, dev-3a 알림 2): a store of n of item into a chest was confirmed — a goal's store, a goal-less errand (the idle work's
    // deposit) alike (AIInventory.Completed). fromSlot · variation: the bag slot it left (-1: not known); chestSlot: the chest's buffer slot it went into. Only a chest of a shared base (any) empties the ledger; what was another's becomes its deposit.
    public static void NoteStored(World world, Entity chest, ObjectID item, int n, int fromSlot = -1, int variation = 0, int chestSlot = -1)
    {
        if (n <= 0 || item == ObjectID.None || !ChestKey(world, chest, out string key, out int x, out int y)) return;
        ChestStoredRole(world, x, y, item, n);   // 상자분류정리 K5 4-2 rank 3: a store confirmed into a spare of the sorted base gives it the group (off: nothing)
        DeferStored(x, y, item, n);   // 상자분류정리 D-S1: a put into the main base takes the carried list down (another's share first; off: nothing)
        AIPlanner.UnusedMovedIn(world, key, item, fromSlot, variation, AIInventory.ChestLocalSlot(world, chest, chestSlot));
        string me = AIAgent.Cur.Name;
        if (Registry.OwedCount(me, item.ToString()) <= 0) return;
        bool inBase = InSharedBase(x, y);
        // 공용 다기지 검수 L1: the entries that go back to this chest's base are emptied first (then those of no known base)
        var bases = SharedBases(); int cb = AIShareBases.IndexAt(bases, x, y);
        int done = Registry.StoreConfirmed(me, item.ToString(), n, key, inBase, NowMs, o => AIShareBases.StoreRank(bases, o, cb));
        if (inBase) M.Deposits.Watch.Stored(item.ToString(), n);   // B-1: a deposit of it went
        AIPlayerSpikeMod.Log(done > 0 ? $"SHARE {me}: owed {item} {done} stored into {key}; owed left [{OwedText(me)}]" : $"SHARE {me}: {item} {n} stored into {key} — {(inBase ? "nothing owed of it" : "not a chest of the shared base: the owed stays")}");
    }
    // impl-5-share-review 8 (검수 impl-2 A1): a give of n of item to receiver / a drop (receiver "") was confirmed (an LLM step or the
    // idle give) — the receiver's own share is handed over; the rest of the ledger no higher than the bag after (ShareRegistry.GaveAway).
    // fromSlot · variation: the bag slot it left (-1: not known)
    public static void NoteGaveAway(World world, Entity player, ObjectID item, int n, string receiver, int fromSlot = -1, int variation = 0)
    {
        if (n <= 0 || item == ObjectID.None) return;
        AIPlanner.UnusedLeft(item, variation, fromSlot);
        string me = AIAgent.Cur.Name;
        if (Registry.OwedCount(me, item.ToString()) <= 0) return;
        int bag = AIInventory.Available(world, player, item);
        int cut = Registry.GaveAway(me, item.ToString(), n, receiver, bag);
        if (cut > 0) AIPlayerSpikeMod.Log($"SHARE {me}: {(string.IsNullOrEmpty(receiver) ? "dropped" : "gave " + receiver)} {item} {n}; owed cut by {cut} to the bag's {bag} (left [{OwedText(me)}])");
    }
    // 커밋 6 (impl-5-share-review K2): the owed items a finished step made (AISmelt.GoalDone hands them over); DepositSteps(false)
    // returns only these, once, right after that step
    // §11 여러 기지: station — the station key that step took at (null: none known; then the base the member is in)
    public static void MarkStepOwed(IList<(string item, int n)> items, string station = null)
    {
        M.Deposits.MarkStep(items, station, NowMs);
    }
    // I took n of item out of a chest (its buffer slot chestSlot) into my bag slot toSlot (-1: not known) — what was deposited for me there shrinks
    public static void NoteTaken(World world, Entity chest, ObjectID item, int n, bool skipUnusedMark = false, int toSlot = -1, int chestSlot = -1, int variation = 0)
    {
        if (n <= 0 || item == ObjectID.None || !ChestKey(world, chest, out string key, out _, out _)) return;
        AIPlanner.UnusedTakeConfirmed(M.Server, M.Player, key, item, AIInventory.ChestLocalSlot(world, chest, chestSlot), toSlot, variation, skipUnusedMark);
        string pst = null, pout = null; bool pick = SmeltOrderOn && PickupNow(item.ToString(), out pst, out pout, false);   // 고침 1 (중2): my own chest take of a moved share too   // 공용 용광로 순서 6-3: a pickup step's take — my order deposits first
        int cut = Registry.TakeConfirmed(AIAgent.Cur.Name, item.ToString(), n, key, pick, out int orderCut);
        if (pick && orderCut > 0) { int up = Order.PickedUp(AIAgent.Cur.Name, pst, pout, orderCut);   // 고침 1 (하3): the order deposits' part only
             AIPlayerSpikeMod.Log($"SMELT-ORDER {AIAgent.Cur.Name}: pickup {item} {n} from {key} — my reservation {cut} used, moved share {up} back"); }
        if (cut > 0) AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: took {item} {n} from {key}; deposited-for-me {cut} used");
        // 실기 1판 D1: the pool part of this take, against the board's count there now (the board shows it after my next upload —
        // asked at the next tick, not after RepublishSeconds)
        if (n - cut > 0 && Board.Chests.TryGetValue(key, out var bc) && bc.Opened)
            Registry.NoteChestTake(AIAgent.Cur.Name, item.ToString(), key, n - cut, bc.Items.TryGetValue(item.ToString(), out int bn) ? bn : 0, NowMs);
        M.Gate.Force();
    }
    // why a batch salvage leaves the gear in that buffer slot of a chest, by the ledger matched with the chest just now (null: it may be taken)
    internal static string SalvageKeptAt(World world, Entity chest, int chestSlot, ObjectID item, int variation, GearFacts matched)
    {
        var roles = UnusedMainRoles(world, out _);
        if (roles == null || matched == null || !ChestKey(world, chest, out string key, out _, out _) || !matched.ChestsRead.Contains(key)) return "장비 판단 기록을 지금 상자와 맞추지 못해 꺼내지 않음";
        if (AIGearSets.Needed(world).Contains(item.ToString())) return "심층이 남긴 장비라 꺼내지 않음";
        string piece = GearJudged.ChestKey(key, AIInventory.ChestLocalSlot(world, chest, chestSlot), item.ToString(), variation);
        if (roles.IsUnused(key)) return AIPlanner.SalvageOk(piece, true) ? null : "심층이 남긴 장비라 꺼내지 않음";
        if (AIPlanner.UnusedSalvageMarks(world, item.ToString(), out _, out _).Contains(piece)) return null;
        return AIPlanner.SalvageOk(piece, false) ? "남이 쓰고 있거나 호스트가 정리에서 뺀 상자라 꺼내지 않음" : "지금은 안 씀으로 정한 장비가 아니라 꺼내지 않음";
    }
    // the board key of a chest entity (chest:<ID>@x,y) and its tile
    private static bool ChestKey(World world, Entity chest, out string key, out int x, out int y)
    {
        key = ""; x = y = 0;
        var em = world.EntityManager;
        if (chest == Entity.Null || !em.Exists(chest) || !em.HasComponent<ObjectDataCD>(chest) || !em.HasComponent<Unity.Transforms.LocalTransform>(chest)) return false;
        var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(chest).Position); x = t.x; y = t.y;
        key = AIPlaces.ObjectId("chest", em.GetComponentData<ObjectDataCD>(chest).objectID.ToString(), x, y);
        return true;
    }
    // 2-3 (R2 · I11): the chest a deposit of item goes into — one I know (AIBase.KnownChests: my memory; basestock.on: a base chest is
    // the table's, #14), in the base the member at (fromX, fromY)
    // is in (§11 여러 기지: any base; none: null — the owed waits), a way known (AIInventory.ErrandRoute, asked for the best few
    // only); its where is chest:x,y. null when none. 검수 impl-2 L12: never a chest seen with no room for item (DepositRoom: how
    // many it takes as last seen).
    public static ShareChestSpot DepositChestFor(World server, Entity player, ObjectID item, float fromX, float fromY)
        => BaseAt(fromX, fromY, out var b) ? DepositChestIn(server, player, item, fromX, fromY, b) : null;
    // §11 여러 기지 (HEAD 결정: 맡기기는 그 시설이 있는 기지 상자): what came out of the station at (sx, sy) beyond my share goes to a chest of
    // the base that station is in (else the base I am in; none: null)
    public static ShareChestSpot DepositChestForStation(World server, Entity player, ObjectID item, float fromX, float fromY, int sx, int sy)
        => AIShareBases.DepositBase(SharedBases(), true, sx, sy, fromX, fromY, out var b) ? DepositChestIn(server, player, item, fromX, fromY, b) : null;
    // the deposit / tidy chest of item inside base b (BaseChestRadius round it), nearest to (fromX, fromY) as AIShareClaims.DepositChest ranks
    // order (not null): no way is planned and nothing is picked — the chests the pick would try go into it in that order (the words of a
    // deposit that failed name the ones not gone to yet: the same picks, not a second rule)
    public static ShareChestSpot DepositChestIn(World server, Entity player, ObjectID item, float fromX, float fromY, ShareBase b, List<ShareChestSpot> order = null, bool fresh = true, int maxRank = 2, Action<bool> onRankSkipped = null)
        => DepositChestInInternal(server, player, item, fromX, fromY, b, order, fresh, null, maxRank, onRankSkipped);

    internal static ShareChestSpot DepositChestInInternal(World server, Entity player, ObjectID item, float fromX, float fromY, ShareBase b, List<ShareChestSpot> order = null, bool fresh = true, AITunnel.MaterialPlans materialPlans = null, int maxRank = 2, Action<bool> onRankSkipped = null, ChestBlocks blocks = null, ChestSlotReserve reserve = null, bool mainOwnedOnly = false, int skip = 0, Func<int, int, bool> within = null)
    {
        var spots = new List<ShareChestSpot>(); var mem = new Dictionary<ShareChestSpot, AIBase.ChestMem>();
        // the bag's slots of the item in the order they are put; skip: how many of it go into chests picked before this one
        var parts = item == ObjectID.None ? null : AIChestRoom.Skip(AIInventoryMenu.StoreParts(server, player, item), skip);
        var tail = new StackKey((int)item);
        foreach (var c in AIBase.KnownChests())   // 기지 자원 동기화 #14: the table's base chests (R2: the executor takes their identifiers, K3)
        {
            if (within != null && !within(c.tile.x, c.tile.y)) continue;
            var s = new ShareChestSpot { Key = $"chest:{c.tile.x},{c.tile.y}", X = c.tile.x, Y = c.tile.y, Known = true, Route = true, Opened = c.openedUnix != 0, Free = c.free, Slots = c.slots, HasItem = item != ObjectID.None && c.items.TryGetValue(item, out int n) ? n : 0,
                Stacks = c.stacks, Parts = parts, Tail = tail, Remembered = !c.fromTable || AIBase.Remembers(c) };   // #36 (G8): on a tie my memory's chest first (its route record fits)
            reserve?.Apply(s);
            spots.Add(s); mem[s] = c;
        }
        Action<ShareChestSpot> full = null;
        Action<ShareChestSpot, string> noWay = null;
        if (blocks != null)
        {
            full = s => blocks.Note(s.X, s.Y, item.ToString(), s.HasItem, -1, mem[s].openedUnix, false,
                ChestBlock.FromErrand(ErrandFailKind.ChestFull, "마지막으로 확인한 상자에 넣을 자리 없음"));
            noWay = (s, why) => blocks.Note(s.X, s.Y, item.ToString(), s.HasItem, -1, mem[s].openedUnix, false,
                ChestBlock.FromErrand(ErrandFailKind.WalkBlocked, why));
        }
        if (mainOwnedOnly)
        {
            var bases = SharedBases();
            Func<int, int, bool> mainOnly = (x, y) => AIShareBases.MainAt(bases, x, y);
            if (RoledDepositIn(server, player, item, fromX, fromY, b, spots, mem, out var roledMain, order, fresh, materialPlans, maxRank, onRankSkipped, full, noWay, mainOnly)) return roledMain;
            return PickByWay(server, player, spots, mem, spots => AIShareClaims.DepositChest(spots, mainOnly, fromX, fromY, StackOf(item), full), order, materialPlans, maxRank, onRankSkipped, noWay);
        }
        if (RoledDepositIn(server, player, item, fromX, fromY, b, spots, mem, out var roled, order, fresh, materialPlans, maxRank, onRankSkipped, full, noWay)) return roled;
        return PickByWay(server, player, spots, mem, spots => AIShareClaims.DepositChest(spots, (x, y) => AIShareBases.InBase(b, x, y), fromX, fromY, StackOf(item), full), order, materialPlans, maxRank, onRankSkipped, noWay);
    }
    // Orders base chests by failure memory rank (0 healthy, 1 walk failed, 2 no way) up to maxRank; reports when higher-rank candidates exist.
    public const int MaxPlans = 4;
    internal static ShareChestSpot PickByWay(World server, Entity player, List<ShareChestSpot> spots, Dictionary<ShareChestSpot, AIBase.ChestMem> mem, Func<List<ShareChestSpot>, ShareChestSpot> pick, List<ShareChestSpot> order = null, AITunnel.MaterialPlans materialPlans = null, int maxRank = 2, Action<bool> onRankSkipped = null, Action<ShareChestSpot, string> noWay = null)
    {
        var route = new Dictionary<ShareChestSpot, bool>(); var rank = new Dictionary<ShareChestSpot, int>();
        foreach (var s in spots) { route[s] = s.Route; rank[s] = AIWayLayer.Memory.ChestRank(new Unity.Mathematics.int2(s.X, s.Y)); }
        var noPlan = new HashSet<ShareChestSpot>(); ShareChestSpot got = null; int plans = 0;
        int max = order != null ? int.MaxValue : MaxPlans;
        int rankCap = maxRank < 0 ? 0 : (maxRank > 2 ? 2 : maxRank);
        for (int r = 0; r <= rankCap && got == null && plans < max; r++)
        {
            foreach (var s in spots) s.Route = route[s] && rank[s] == r && !noPlan.Contains(s);
            while (plans < max)
            {
                var best = pick(spots); if (best == null) break;
                plans++;
                if (order != null) { order.Add(best); noPlan.Add(best); best.Route = false; continue; }
                string routeWords = AIInventory.ErrandRoute(server, player, mem[best], out int steps, out _, materialPlans: materialPlans);
                if (steps >= 0) { got = best; break; }
                noWay?.Invoke(best, routeWords);
                noPlan.Add(best); best.Route = false;
            }
        }
        if (got == null && order == null && rankCap < 2 && (onRankSkipped != null || noWay != null))
        {
            foreach (var s in spots) s.Route = route[s] && rank[s] > rankCap && !noPlan.Contains(s);
            var skipped = pick(spots);
            onRankSkipped?.Invoke(skipped != null);
            if (skipped != null) noWay?.Invoke(skipped, "상자 접근 실패 기록으로 보류");
        }
        foreach (var s in spots) s.Route = route[s] && !noPlan.Contains(s);
        return got;
    }
    // 검수 impl-2 L12: how many of item a deposit chest takes as last seen (not opened: AIShareClaims.RoomUnknown)
    public static int DepositRoom(ShareChestSpot spot, ObjectID item) => AIShareClaims.Room(spot, StackOf(item));
    internal static int StackOf(ObjectID item) => item == ObjectID.None || PugDatabase.GetObjectInfo(item, 0)?.isStackable != false ? AIShareClaims.RoomUnknown : 1;
    // 검수 impl-2 B-2 (dev-3a: the craft button's press site): a recipe button draws the bag first — true when need units of item would
    // reach into another's share I carry (need > bag − OwedCount(item)); then deposit first (DepositSteps) instead of pressing.
    // bag: what the bag holds of item now (not less the owed).
    public static bool MustDepositBeforeUse(string item, int need, int bag) => !string.IsNullOrEmpty(item) && AIShareRules.MustDepositBeforeUse(need, bag, OwedCount(item));
    // a press site that stopped for that (smelt put now; the craft button once dev-3a calls it) marks it; DepositFirstWanted reads
    // the mark for DepositFirstSeconds (the plan queue may put the deposit before the running step: AIShare.DepositSteps(true))
    public const long DepositFirstMs = ShareDepositState.DepositFirstMs;
    public static void DepositFirst(string item, string why)
    {
        if (string.IsNullOrEmpty(item)) return;
        var m = M; m.Deposits.DepositFirst(item, NowMs);
        if (m.Said.Add("depfirst:" + item)) { if (m.Said.Count > 64) m.Said.Clear(); AIPlayerSpikeMod.Log($"SHARE {AIAgent.Cur.Name}: deposit first — {why}"); }
    }
    public static bool DepositFirstWanted(out string item)
    {
        var request = M.Deposits;
        item = request.FirstItem;
        if (item != null && request.FirstActive(NowMs) && OwedCount(item) > 0) return true;
        item = null;
        return false;
    }

    // impl-5-share-review K6: what of item in my bag is another's share (owed with an owner) — the bag counts less this. Surplus I
    // carry is not kept from my own use (it is only deposited when a deposit step can).
    public static int OwedCount(string item) => Registry.OwedForOthers(AIAgent.Cur.Name, item);
    // How many of n the item's lock lets a deposit put into a chest of base chestBase (an index of SharedBases), with bag of it in the bag:
    // the most of what is over the lock, what goes back to others there first and, in the main base, what a store naming it while locked left
    // to be put in.
    internal static int LockCap(string item, int n, int bag, int chestBase)
    {
        int keep = AIPlanner.EffectiveStoreKeep(M.Server, M.Player, item);
        if (keep == 0) return n;
        string me = AIAgent.Cur.Name;
        var bases = SharedBases();
        int back = Registry.ReturnFirst(me, item, o => AIShareBases.StoreRank(bases, o, chestBase));
        int over = keep == AIBagLock.All ? 0 : Math.Max(0, bag - keep);
        if (chestBase >= 0 && bases[chestBase].Main) over = Math.Max(over, _defer.OverLock(me, item));
        return Math.Min(n, Math.Max(back, over));
    }
    public static List<ShareOwed> Owed() => Registry.Owed(AIAgent.Cur.Name);

    // 5-4 (R3): the store steps (kind deposit) that empty the owed ledger — one per item, "store <item> <n> chest:x,y" into the
    // deposit chest (DepositChestFor; dev-3a 알림 2: a chest in my memory), n no more than the bag holds. No chest: none for that
    // item and an event once (G4).
    // impl-5-share-review K2 (the contract): DepositSteps(false) — right after a step that ended well (OnGoalEnded) — returns only
    // the owed that very step made (AISmelt.GoalDone → MarkStepOwed; read once, within StepOwedSeconds), wherever the member is.
    // The rest of the ledger (a deposit that failed, owed left from a step that did not end well) is emptied only by
    // DepositSteps(true): at the front of a new plan, before a step that leaves the base (T2) and in the idle work — each only
    // when this member is at the shared base (BaseChestRadius, the one radius: TidyRadius is it).
    public const long StepOwedMs = ShareDepositState.StepOwedMs;
    // 상자분류정리 D-S1 (review-ds1 C3): carried — the member's carried items join (the idle deposit and the leave deposit only; a new plan's
    // front and deposit first leave them in the bag: they are the member's own, the plan may use them)
    public static List<PlanStep> DepositSteps(bool atBaseOnly, bool carried = false)
    {
        var res = new List<PlanStep>(); var m = M; string me = AIAgent.Cur.Name;
        var owed = Registry.Owed(me);
        if (owed.Exists(o => o.ForMember == ""))
        {
            var named = AIPlanner.LlmStoreItems(m.Server, m.Player);   // surplus a store step of the plan puts in goes where that step says
            owed = owed.FindAll(o => o.ForMember != "" || !named.Contains(o.Item));
        }
        Dictionary<string, int> only = null;
        if (!atBaseOnly)
        {
            only = m.Deposits.TakeStep(NowMs);
            if (only == null) return res;
        }
        if ((owed.Count == 0 && !(carried && DeferAny())) || !m.Placed) return res;   // 상자분류정리 D-S1: something carried goes on too (off: DeferAny false, as before)
        // §11 여러 기지: the base the deposit goes to — after a step, that step's station's base (else mine); otherwise the base I am
        // in. None: nothing now (the ledger keeps it until I am at a base). The one shared base radius (TidyRadius = it).
        int stx = 0, sty = 0;
        bool hasStation = !atBaseOnly && AISmeltRules.TryStationTile(m.Deposits.Station ?? "", out stx, out sty);
        if (!AIShareBases.DepositBase(SharedBases(), hasStation, stx, sty, m.X, m.Y, out var dbase)) return res;
        var defer = atBaseOnly && carried ? DeferDeposits(m.Server, m.Player, dbase) : null;   // 상자분류정리 D-S1 규칙 5: the carried items, in the sorted main base only (off: null)
        // 공용 다기지 검수 L1 (HEAD 결정: 맡기기는 꺼낸 시설의 기지): the deferred deposit (atBaseOnly) takes only the entries that go back to
        // the base I stand in (their station's / chest's base) or of no known base (the standing base's rule); those of another
        // known base wait in the bag until I am there
        if (atBaseOnly)
        {
            var bases = SharedBases(); int here = AIShareBases.IndexAt(bases, m.X, m.Y);
            int all = owed.Count; owed = owed.FindAll(o => AIShareBases.DepositsHere(bases, o, here));
            if (owed.Count == all) m.Said.Remove("elsewhere"); else if (m.Said.Add("elsewhere")) AIPlayerSpikeMod.Log($"SHARE {me}: {all - owed.Count} owed entr(y/ies) go back to another base's chest — kept in the bag until there");   // once while some wait
            if (owed.Count == 0 && defer == null) return res;
        }
        var sum = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var o in owed) sum[o.Item] = (sum.TryGetValue(o.Item, out int n) ? n : 0) + o.Count;
        if (defer != null) foreach (var (dit, dn) in defer) sum[dit] = AIChestSortDefer.DepositSum(sum.TryGetValue(dit, out int dv) ? dv : 0, dn);   // D-S1 (review-ds1 F1): max(the ledger's share, the carried count) — the carried count holds the ledger's part already
        if (only != null) foreach (var it in new List<string>(sum.Keys)) sum[it] = only.TryGetValue(it, out int n2) ? Math.Min(sum[it], n2) : 0;
        var allBases = SharedBases(); int toBase = allBases.FindIndex(b => b.Id == dbase.Id);
        using (var mp = new AITunnel.MaterialPlans())
        foreach (var kv in sum)
        {
            if (!Enum.TryParse(kv.Key, out ObjectID id)) continue;
            int bag = AIInventory.Available(m.Server, m.Player, id), n = Math.Min(kv.Value, bag);
            n = Math.Min(n, Math.Max(0, bag - AIBasePlan.Carried(me, kv.Key)));   // 기지 설계 ②단계 N8 (4.6): a station carried for a move is not deposited
            int free = LockCap(kv.Key, n, bag, toBase), onLedger = 0;
            var rows = owed.FindAll(o => o.Item == kv.Key && AIShareBases.DepositsHere(allBases, o, toBase));   // the rows of the base it goes to
            foreach (var o in rows) onLedger += o.Count;
            int kept = Math.Min(n, onLedger) - free;
            if (kept > 0) Registry.DropSurplus(me, kv.Key, kept, rows);   // the lock keeps it: no longer on its way to a chest
            n = free;
            if (n <= 0) continue;
            var spot = DepositChestInInternal(m.Server, m.Player, id, m.X, m.Y, dbase, materialPlans: mp);
            if (spot == null)
            {
                if (m.Said.Add("nochest:" + kv.Key)) { AIPlanner.AddEventRecord(EventRecord.StorageDepositNoChest(DeferCarriedOnly(kv.Key, owed.Exists(o => o.Item == kv.Key)), kv.Key, n, AIShareBases.WordOf(SharedBases(), dbase)), force: false); AIPlayerSpikeMod.Log($"SHARE {me}: no deposit chest for {kv.Key} {n}"); }
                continue;
            }
            m.Said.Remove("nochest:" + kv.Key);
            n = Math.Min(n, DepositRoom(spot, id));   // 검수 impl-2 L12: no more than the chest takes as last seen
            if (n <= 0) continue;
            res.Add(new PlanStep("store", kv.Key, n, spot.Key));
            m.Deposits.Watch.Offered(res[res.Count - 1], kv.Key, NowMs);   // B-1
            foreach (var o in owed) if (o.Item == kv.Key) o.ToChest = spot.Key;
        }
        return res;
    }
}
