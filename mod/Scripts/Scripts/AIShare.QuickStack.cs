// AIShare — the facts the base quick stack reads (rules: Core/AIQuickStackRules.cs; the run: AIQuickStack.cs). Everything here only
// reads: the ledger, the refill debts, the stash, the roles, a carry mark, the events and the chosen hands are left as they are.
//   QuickStackPut       the tidy's put count per item as T3 / ⑥ would plan it now
//   QuickStackOwedRows  the deposits still to make at this base (they come before a round)
//   QuickStackSlots     the carried slots that hold something
//   QuickStackChests    the entities the press may send to, each with its contents and whether it is an approved role chest
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

public static partial class AIShare
{
    internal static Dictionary<string, int> QuickStackPut(World w, Entity p, bool wait)
    {
        var res = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!AITestSwitches.ChestSortActive) return res;
        var m = M;
        if (!m.Placed || w == null || !InMainBase(m.X, m.Y)) return res;
        var needs = TidyIdleNeeds(wait, out string src);
        var items = ReadTidyItemsReadOnly(w, p, needs);
        StashOnReadOnly(items, src);
        foreach (var t in AIShareRules.TidyPlan(items, wait ? (ICollection<string>)AIPlanner.Cur.TidyWait.Failed : Bag.T3Failed, AIShareRules.TidyAt.Idle)) res[t.Item] = t.Put;
        return res;
    }
    // the owed entries of mine that go into a chest of the base I stand in and are in the bag now, counted by item — the ledger
    // is read as it is: no deposit step is made, no chest picked, nothing said
    internal static int QuickStackOwedRows(World w, Entity p)
    {
        var m = M; var bases = SharedBases(); int here = AIShareBases.IndexAt(bases, m.X, m.Y);
        var owed = new List<(string item, int count, bool here)>();
        foreach (var o in Registry.Owed(AIAgent.Cur.Name)) if (o != null) owed.Add((o.Item, o.Count, AIShareBases.DepositsHere(bases, o, here)));
        return AIQuickStackRules.OwedRows(owed, it => Enum.TryParse(it, out ObjectID id) ? AIInventory.Available(w, p, id) : 0);
    }
    // StashOn's values with nothing carried, said or written
    private static void StashOnReadOnly(List<TidyItem> items, string planSource)
    {
        var led = AIPlanner.Cur.BagStash; float now = Time.realtimeSinceStartup; string running = AIPlanner.Cur.Plan.KeepsSource;
        foreach (var t in items)
        {
            t.On = true;
            if (!AIShareRules.IsGearKind(t.Kind)) t.Stash = led.KeepForCarried(t.Item, planSource, running, now);
            t.Foretold = led.Foretold(t.Item, now);
        }
    }

    internal static List<QsSlot> QuickStackSlots(World w, Entity p, ICollection<int> locked)
    {
        var l = new List<QsSlot>(); var em = w.EntityManager;
        int held = AIBody.HeldHotbarSlot(em, p); AIInventory.ChosenSlots(out int mining, out int weapon);
        var led = AIPlanner.Cur.BagStash; float now = Time.realtimeSinceStartup;
        foreach (int i in AIInventory.CarriedSlots(w, p))
        {
            if (!AIInventory.Read(w, p, i, out var x) || x.objectID == ObjectID.None) continue;
            string it = x.objectID.ToString(); var info = AIInventory.Info(x);
            l.Add(new QsSlot
            {
                Slot = i, Item = it, Variation = x.variation, Amount = x.amount, Stackable = info != null && info.isStackable,
                Main = AIInventory.IsMain(w, p, i), Kind = KindOn(w, x.objectID, x.variation), Foretold = led.Foretold(it, now),
                OwedOthers = OwedForOthersReadOnly(it) > 0, UnusedCarry = AIPlanner.UnusedCarryHas(it),
                Hand = i == held || i == mining || i == weapon, Locked = locked != null && locked.Contains(i),
            });
        }
        return l;
    }

    // entities: what the game's own query finds round the player, nearest first. A chest is approved when it is a row of the main
    // base's table read fresh (its base loaded), opened and live, not left out and not [안 씀], whose row is of this very chest (the
    // table's key at that tile is the entity's own key now: a chest put there in place of another does not take the old row's
    // standing), and every item in it now is in place by the roles. The roles are the ones the last role read kept (a role change
    // drops them) — none kept (roled false): nothing is approved; they are not read again here, because that read syncs and may
    // save them
    internal static List<QsChest> QuickStackChests(World w, IList<Entity> entities, out bool roled)
    {
        var res = new List<QsChest>(); var em = w.EntityManager;
        var main = AIShareBases.Main(SharedBases());
        ChestRoleTable roles = ScopeOfBase(main) == ChestSortScope.Full && _roledAt.TryGetValue(main.Id ?? "", out var kept) ? kept.roles : null;
        roled = roles != null && roles.Assigned && roles.Roled;
        var views = new Dictionary<(int, int), BaseStockRowView>();
        if (roled) foreach (var v in BaseChestRows()) if (v != null && v.Row != null && v.Base == main.Id) views[(v.Row.X, v.Row.Y)] = v;
        foreach (var ent in entities)
        {
            var c = new QsChest { Id = ent.Index + ":" + ent.Version };
            if (!em.Exists(ent)) { res.Add(c); continue; }
            if (em.HasComponent<LocalTransform>(ent)) { var pos = em.GetComponentData<LocalTransform>(ent).Position; c.X = pos.x; c.Y = pos.z; }
            bool readable = em.HasBuffer<ContainedObjectsBuffer>(ent) && em.HasBuffer<InventoryBuffer>(ent), cantAdd = false;
            var live = new SortChest();
            if (readable)
            {
                var buf = em.GetBuffer<ContainedObjectsBuffer>(ent, true); var invs = em.GetBuffer<InventoryBuffer>(ent, true);
                for (int j = 0; j < invs.Length; j++)
                {
                    if (invs[j].cantAddObjectsToInventory) cantAdd = true;
                    int end = Math.Min(buf.Length, invs[j].startIndex + invs[j].size);
                    for (int i = Math.Max(0, invs[j].startIndex); i < end; i++)
                    {
                        var x = buf[i];
                        if (x.objectID == ObjectID.None) { c.Slots.Add(new QsChestSlot()); continue; }
                        var info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
                        bool stack = info != null && info.isStackable; string it = x.objectID.ToString();
                        c.Slots.Add(new QsChestSlot { Item = it, Variation = x.variation, Amount = x.amount, Stackable = stack });
                        live.Items[it] = live.Has(it) + (stack ? x.amount : 1);
                    }
                }
            }
            bool keyed = ChestKey(w, ent, out string key, out int tx, out int ty);
            if (keyed) c.Where = key;
            if (roled && keyed && readable && !cantAdd && !em.HasBuffer<CanCraftObjectsBuffer>(ent) && !em.HasComponent<PlayerGhost>(ent)
                && views.TryGetValue((tx, ty), out var view) && view.Row.Key == key && view.Fresh && view.Live && !view.Stale && view.Row.Opened
                && !roles.Keep(view.Row.Key) && !roles.IsUnused(view.Row.Key))
            {
                live.Key = view.Row.Key;
                c.Approved = AIChestSort.MisplacedSlots(live, roles, it => GroupOfName(w, it), it => StackOfName(w, it)) == 0;
            }
            res.Add(c);
        }
        return res;
    }
}
