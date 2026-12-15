// 기지 자원 동기화 K5b N3 (사용자 결정, 2026-11-16, work/2026-11/2026-11-16-basestock-n3고침.md): the game side of 'an LLM store with no
// where whose item holds another's share goes only into a base chest, else it is held'. The rule is Core (Core/AIOwedStore.cs); the plan
// side is AIPlanner.OwedStore.cs. No new list or file: the owed ledger is the record (the deposit's own path, DepositSteps(true), puts it
// in later), and no new walk or chest pick: the base chest is the deposit's (DepositChestIn).
//   OwedStoreTurn   the step's turn (the base chest found when ToBaseChest; the split of a store naming no item — HEAD 결정 1)
//   OwedStoreRouted a step set into that base chest — watched until it ends (OwedStoreEnded; Core OwedStoreBook): its blocked words are this
//                   rule's (OwedStoreIsRouted). A store that failed is tried again whenever it is asked — no rest
//   OwedStoreHeld   the step's end words (AIOwedStore.HeldText)
//   OwedHostStore   the host's '/ai goal 보관' with no where (HEAD 결정 2): into the base chest (marked: OwedHostIs), else not started
// The item is read as the executor reads it (AIGoals.TryItemPublic: any case, the aliases — 검수 중-1). A check that fails once another's
// share is known holds (검수 하-4: never the old path, which may be a chest outside the bases).
// With no debt to others in my bag, return AsBefore without further reads or logging.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    private static readonly OwedStoreBook _owedBook = new OwedStoreBook();

    // the step's turn. A named item (or the item of a named slot): Pick (spot: the base chest when ToBaseChest). No item and no slot (the
    // bag's storables, HEAD 결정 1): Split (split: the steps in its place, its held items) or Held (every owed item held, nothing else to store)
    internal static OwedStorePick OwedStoreTurn(World server, Entity player, PlanStep st, string kind, out ShareChestSpot spot, out OwedSplit split)
    {
        spot = null; split = null;
        if (st == null || server == null || st.Do != "store" || kind != null || !AIOwedStore.NoWhere(st.Where)) return OwedStorePick.AsBefore;
        bool owedKnown = false;
        try
        {
            string me = AIAgent.Cur.Name;
            if (!Registry.Owed(me).Exists(o => o.ForMember != "")) return OwedStorePick.AsBefore;   // no another's share in my bag: as before (nothing more read)
            owedKnown = true;
            bool noItem = string.IsNullOrEmpty(st.Item) || st.Item == "null" || st.Item == "none";
            ObjectID id = ObjectID.None;
            if (!noItem) { if (!AIGoals.TryItemPublic(st.Item, out id, out _)) return OwedStorePick.AsBefore; }   // 검수 중-1: as the executor reads it
            else if (st.Slot >= 0) { if (AIInventory.Read(server, player, st.Slot, out var sx)) id = sx.objectID; }   // a slot named: its item
            float3 p = AIBody.Pos(server, player); var b = AIShareBases.Standing(SharedBases(), p.x, p.z);   // the base I stand in, else the main base
            if (noItem && st.Slot < 0)
            {
                var bag = new List<OwedBagItem>(); var at = new Dictionary<ObjectID, OwedBagItem>();
                foreach (var s in AIBase.Storable(server, player, ObjectID.None))
                {
                    if (!at.TryGetValue(s.id, out var row)) { at[s.id] = row = new OwedBagItem { Item = s.id.ToString() }; bag.Add(row); }
                    row.Bag += s.amount;
                }
                foreach (var row in bag)
                {
                    row.OwedOthers = Registry.OwedForOthers(me, row.Item);
                    if (row.OwedOthers <= 0) continue;
                    row.OwedAll = Registry.OwedCount(me, row.Item);
                    if (Enum.TryParse(row.Item, out ObjectID rid)) row.BaseChest = DepositChestIn(server, player, rid, p.x, p.z, b)?.Key;
                }
                split = AIOwedStore.Split(st.Do, false, st.Where, st.Item, st.Slot, bag);
                return split == null ? OwedStorePick.AsBefore : split.Steps.Count == 0 ? OwedStorePick.Held : OwedStorePick.Split;
            }
            if (id == ObjectID.None) return OwedStorePick.AsBefore;
            string it = id.ToString();
            int others = Registry.OwedForOthers(me, it);
            if (others <= 0) return OwedStorePick.AsBefore;   // a store of my own only: as before
            int bagN = AIInventory.Available(server, player, id);
            if (bagN > 0) spot = DepositChestIn(server, player, id, p.x, p.z, b);
            return AIOwedStore.Pick(new OwedStoreFacts { Do = st.Do, CodeStep = false, Where = st.Where, Item = it, Bag = bagN, OwedOthers = others, BaseChest = spot != null });
        }
        catch (Exception e)
        {
            split = null; spot = null;
            if (!owedKnown) { AIPlayerSpikeMod.LogError("share: owed store check failed (as before)", e); return OwedStorePick.AsBefore; }
            AIPlayerSpikeMod.LogError($"OWED-STORE {AIAgent.Cur.Name}: the check of '{st.Text}' failed with another's share in the bag — held (never a chest outside the bases)", e);
            return OwedStorePick.Held;
        }
    }
    internal static void OwedStoreRouted(PlanStep st, string item) => _owedBook.Routed(AIAgent.Cur.Name, st, item);
    // merge-bs: a step N3 sent to a base chest (still watched)
    internal static bool OwedStoreIsRouted(PlanStep st) => _owedBook.IsRouted(AIAgent.Cur.Name, st);
    // the base chests this rule's store of item would go to, in the deposit's order (DepositChestIn's own picks, no way planned): the
    // words of one that failed name those not gone to yet
    internal static List<(int x, int y)> OwedStoreOrder(World server, Entity player, ObjectID item)
    {
        var l = new List<(int x, int y)>();
        float3 p = AIBody.Pos(server, player); var b = AIShareBases.Standing(SharedBases(), p.x, p.z);
        var order = new List<ShareChestSpot>(); DepositChestIn(server, player, item, p.x, p.z, b, order);
        foreach (var s in order) l.Add((s.X, s.Y));
        return l;
    }
    // the deposit's own order of the chests it would try: the first MaxPlans each found no way (with what memory saw in them now), the
    // rest counted as not measured (OwedTriedChests renders them)
    static OwedTriedChests TriedBaseChests(World server, Entity player, ObjectID item)
    {
        var known = AIBase.KnownChests(); long now = NowMs / 1000; var l = new List<OwedTriedChest>();
        var order = OwedStoreOrder(server, player, item);
        for (int i = 0; i < order.Count && i < MaxPlans; i++)
        {
            var (x, y) = order[i];
            var m = known.Find(k => k.tile.x == x && k.tile.y == y);
            l.Add(m == null ? new OwedTriedChest(x, y, false) : new OwedTriedChest(x, y, true, m.openedUnix != 0, m.openedUnix, m.free, m.items.TryGetValue(item, out int n) ? n : 0));
        }
        return OwedTriedChests.Of(item.ToString(), now, l, order.Count - l.Count);
    }
    // the host's store set into a base chest by this rule (its where filled by OwedHostStore): its blocked words are this rule's
    internal static bool OwedHostIs(string item, string where) => _owedBook.IsHostRouted(AIAgent.Cur.Name, item, where);
    // merge-bs (HEAD 결정, 합칠 때 할 일 8 host): the host store N3 sent to a base chest that K5 finds no room for by its table (a fact known
    // before a walk) — held as N3 holds (the owed stays); the words for the host: the chests the table saw full (r) and when the table of
    // where was read
    internal static string OwedHostBlocked(World server, Entity player, ObjectID item, int count, int keep, int slot, ExpandResult r, string where)
    {
        string me = AIAgent.Cur.Name;
        string why = AIOwedStore.FormatHeldFact(OwedStoreHeldOf(server, player, new PlanStep("store", item.ToString(), count, null, keep, slot), null, OwedStoreHeldKind.SingleTableFull, StoreTableAge(server, player, where), StoreFullChests.Of(r)));
        AIPlayerSpikeMod.Log($"OWED-STORE {me}: host store {item} — its base chest has no room by the table (K5: 넣을 상자 없음) — held, not started: {why}");
        return why;
    }
    // OnGoalEnded: a routed step ended — its watch ends (a store asked again is tried again: the failure memory orders the base chests)
    internal static void OwedStoreEnded(PlanStep cur, bool done)
    {
        string me = AIAgent.Cur.Name;
        string item = _owedBook.Ended(me, cur);
        if (item != null && !done) AIPlayerSpikeMod.Log($"OWED-STORE {me}: the store of {item} into a base chest ended not done (held; asked again it is tried again)");
    }
    // Structured held fact shared by event records, step end reasons, and host replies.
    internal static OwedStoreHeldFact OwedStoreHeldOf(World server, Entity player, PlanStep st, OwedSplit split, OwedStoreHeldKind kind = OwedStoreHeldKind.SingleNoChest, ChestTableAge tableAge = null, StoreFullChests fullAt = null)
    {
        try
        {
            if (split != null) return new OwedStoreHeldFact(OwedStoreHeldKind.ListNoChest, list: split.Held);
            ObjectID id = ObjectID.None;
            if (!string.IsNullOrEmpty(st.Item) && st.Item != "null" && st.Item != "none") { if (!AIGoals.TryItemPublic(st.Item, out id, out _)) id = ObjectID.None; }
            else if (st.Slot >= 0 && AIInventory.Read(server, player, st.Slot, out var sx)) id = sx.objectID;
            if (id == ObjectID.None) return OwedStoreHeldFact.Error;
            string me = AIAgent.Cur.Name, it = id.ToString();
            int bag = AIInventory.Available(server, player, id), held = AIOwedStore.HeldCount(Registry.OwedCount(me, it), bag);
            int own = AIOwedStore.OwnLeft(st.Count, st.Keep, bag, held);
            var tried = kind == OwedStoreHeldKind.SingleNoChest ? TriedBaseChests(server, player, id) : OwedTriedChests.None;
            return new OwedStoreHeldFact(kind, it, held, own, tableAge: tableAge, fullAt: fullAt, tried: tried);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("share: owed held words failed (the plain words)", e); return OwedStoreHeldFact.Error; }
    }
    internal static string OwedStoreHeld(World server, Entity player, PlanStep st, OwedSplit split)
        => AIOwedStore.FormatHeldFact(OwedStoreHeldOf(server, player, st, split));
    // HEAD 결정 2: the host's '/ai goal 보관 [item]' with no where — the same rule. Not this case: true, where untouched. ToBaseChest: true,
    // where = that base chest. Held, or a store naming no item with another's share among the bag (a goal cannot be split): false, why =
    // the words for the host (the owed stays)
    internal static bool OwedHostStore(World server, Entity player, ObjectID item, int count, int keep, int slot, ref string where, out string why)
    {
        why = null;
        if (!AIOwedStore.NoWhere(where)) return true;
        var st = new PlanStep("store", item == ObjectID.None ? null : item.ToString(), count, null, keep, slot);
        var pick = OwedStoreTurn(server, player, st, null, out var spot, out var split);   // never throws: a failed check after the owed is known is Held
        if (pick == OwedStorePick.AsBefore) return true;
        if (pick == OwedStorePick.ToBaseChest) { where = spot.Key; _owedBook.HostRouted(AIAgent.Cur.Name, st.Item, spot.Key); AIPlayerSpikeMod.Log($"OWED-STORE {AIAgent.Cur.Name}: host store '{st.Text}' — another's share: into the base chest {spot.Key}"); return true; }
        why = pick == OwedStorePick.Split ? AIOwedStore.HostSplitText(split) : OwedStoreHeld(server, player, st, split);
        AIPlayerSpikeMod.Log($"OWED-STORE {AIAgent.Cur.Name}: host store '{st.Text}' not started — {why}");
        return false;
    }
}
