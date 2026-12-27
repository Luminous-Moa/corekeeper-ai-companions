// AIBagLedger — what came into an AI character's bag, and out of which holder, read just before and just after the one step where the game
// moves things between inventories and crafts (InventoryUpdateSystem). Reads the world only; it changes no queue, no inventory and no entity.
//   before   the queued changes and crafts that would put something into a character's bag: its whole bag (hands, cursor and worn gear with
//            it) and the holder of each such change (an item on the ground, a chest, a station, a grave) are counted
//   after    the same are counted again and AIBagMatch says which counts agree. A tick with no such change reads the queues alone.
// What is told of the counts that agree:
//   a grave of the character's own opened (nothing of it may have come in: every slot taken), and an item that fell out of it picked up   AIExperience.DownBack ("open", "pickup")
//   an item from the ground whose origin is known and was seen by this character (AIDeathWatch), the grave of another AI character or
//   the host, one out of a chest, one out of a station's output slot, one made on the spot   AIExperience.ItemFrom
// An item from the ground holding more than it fell with (others merged into it on the ground) has an origin only when the death watch
// knows all of it (AIDeathWatch.TryOrigin); else none, even out of the character's own grave, and the BAG line says why, also for an item
// left out. The items on the ground taken from are told to the death watch after every bag is told (AIDeathWatch.Taken).
// What was picked up from the ground without room for all of it falls again as a new thing: the death watch is told what fell, where and of
// which origin (AIDeathWatch.FellAgain). What came in of it is recorded when all that gave some of it are of one origin.
// A boss's chest is known with what it held as it appeared (BossChests): every step that touches it is counted, whoever moves things, and an
// item in it is the boss's while its count is what is left of that and no step both put it in and took it out; from then on it comes out of a
// chest like any other. Each item is told by its own.
// Every tick that moved something into a bag writes one BAG line: what was recorded with its source or why there is none, what was left out.
// An exception here or in the death watch turns both off for the world.
using System;
using System.Collections.Generic;
using System.Text;
using Inventory;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

[DisableAutoCreation]
[UpdateInGroup(typeof(InventorySystemGroup))]
[UpdateBefore(typeof(InventoryUpdateSystem))]
public sealed partial class BagLedgerBeforeSystem : SystemBase
{
    EntityQuery _queue;
    protected override void OnCreate() { _queue = GetEntityQuery(ComponentType.ReadOnly<InventoryChangeBuffer>()); }
    protected override void OnUpdate() { AIBagLedger.Before(World, _queue); }
}

// before the emptied items on the ground are marked destroyed and before the systems that act on the step's results
[DisableAutoCreation]
[UpdateInGroup(typeof(InventorySystemGroup))]
[UpdateAfter(typeof(InventoryUpdateSystem))]
[UpdateBefore(typeof(DestroyIfInventoryEmptySystem))]
[UpdateBefore(typeof(InventoryResultEvaluationSystemGroup))]
public sealed partial class BagLedgerAfterSystem : SystemBase
{
    protected override void OnUpdate() { AIBagLedger.After(World); }
}

public static class AIBagLedger
{
    // Slot: what a station's output slot holds, before and after. At: where the game drops what the bag has no room for
    sealed class Holder { public Entity E; public float3 At; public readonly AIBagMatch.Side Counts = new AIBagMatch.Side(); public (int id, int variation, int n) SlotBefore, SlotAfter; }
    // one character's bag in this tick's step and the holders its changes take from; Moves and Crafts: its queued changes of any kind and
    // its queued crafts, Craft the last of them that puts what it makes into the bag
    sealed class Bag
    {
        public Entity Player; public readonly AIBagMatch.Side Counts = new AIBagMatch.Side(); public readonly List<Holder> From = new List<Holder>();
        public int Moves, Crafts; public CraftActionData? Craft;
    }
    // the chest a boss left. Step: counted in this step; Into, OutOf: the items this step may put into it / take out of it
    sealed class Chest
    {
        public AIDeathWatch.Origin Of; public AIBagMatch.Remains Left; public AIBagMatch.RewardRemains RewardLeft; public Holder Step;
        public readonly HashSet<(int id, int variation)> Into = new HashSet<(int, int)>(), OutOf = new HashSet<(int, int)>();
    }
    // one item told once for a source, from every holder of this step that is the same source
    sealed class Got { public string Item; public AIItemSource From; public int N; }
    // an own grave this character opened: the event's key and its down's
    struct Opening { public string Key, Down; }

    static World _world;
    static bool _broken;   // an exception seen in this world: off until the world changes
    static int _held;      // the holders of Holders in use this tick
    static bool _read;     // this tick's step has bags read before it
    static readonly Bag[] Bags = MakeBags();   // by AIAgent.Index
    static readonly Bag HostBag = new Bag();
    static readonly List<Holder> Holders = new List<Holder>();
    static readonly Dictionary<Entity, Opening> Opened = new Dictionary<Entity, Opening>();   // by grave
    static readonly Dictionary<Entity, Chest> BossChests = new Dictionary<Entity, Chest>();

    static Bag[] MakeBags() { var l = new Bag[AIAgent.All.Length]; for (int i = 0; i < l.Length; i++) l[i] = new Bag(); return l; }

    /// <summary>AIPlayerSpikeMod.Update, hosted: the two systems put into this server world once.</summary>
    public static void Frame(World server)
    {
        if (_world == server) return;
        _world = server; _broken = false; Forget(); Opened.Clear(); BossChests.Clear();
        try
        {
            if (server.GetExistingSystemManaged<BagLedgerBeforeSystem>() != null) return;
            var group = server.GetOrCreateSystemManaged<InventorySystemGroup>();
            group.AddSystemToUpdateList(server.GetOrCreateSystemManaged<BagLedgerBeforeSystem>());
            group.AddSystemToUpdateList(server.GetOrCreateSystemManaged<BagLedgerAfterSystem>());
            group.SortSystems();
        }
        catch (Exception e) { Off(e); }
    }

    static void Off(Exception e)
    {
        AIDeathWatch.Stop(_world); Stop(_world);
        AIPlayerSpikeMod.LogError("bag ledger: failed; it and the death watch are off for this world", e);
    }
    internal static void Stop(World server) { _world = server; _broken = true; Forget(); Opened.Clear(); BossChests.Clear(); }

    static void Forget()
    {
        _read = false; _held = 0;
        foreach (var b in Bags) { b.Player = Entity.Null; b.From.Clear(); }
        HostBag.Player = Entity.Null; HostBag.From.Clear();
        foreach (var c in BossChests.Values) { c.Step = null; c.Into.Clear(); c.OutOf.Clear(); }
    }

    /// <summary>A boss's chest as it appears, with what it holds now; the kinds of things in it.</summary>
    internal static int BossChest(World server, Entity chest, AIDeathWatch.Origin of)
    {
        if (_broken || server != _world) return 0;
        var em = server.EntityManager;
        List<Entity> gone = null;
        foreach (var k in BossChests.Keys) if (!AIObjects.IsThere(em, k)) (gone ?? (gone = new List<Entity>())).Add(k);
        if (gone != null) foreach (var k in gone) BossChests.Remove(k);
        var held = new Dictionary<(int id, int variation), int>();
        Count(em, chest, held);
        var left = new AIBagMatch.Remains(held);
        var rewardLeft = new AIBagMatch.RewardRemains(held);
        if (left.Kinds > 0) BossChests[chest] = new Chest { Of = of, Left = left, RewardLeft = rewardLeft };
        return left.Kinds;
    }

    // Read-only check of whether a tracked boss chest with remaining original loot stands at tile (x, y).
    internal static bool HasBossRewardAt(World server, int x, int y)
    {
        if (_broken || server == null || server != _world || !server.IsCreated || BossChests.Count == 0) return false;
        var em = server.EntityManager;
        foreach (var kv in BossChests)
        {
            var e = kv.Key;
            var c = kv.Value;
            if (c == null || c.RewardLeft == null || c.RewardLeft.Kinds <= 0) continue;
            if (!em.Exists(e) || em.HasComponent<PickUpItemCD>(e) || !em.HasBuffer<ContainedObjectsBuffer>(e) || !em.HasComponent<LocalTransform>(e)) continue;
            var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            if (t.x == x && t.y == y) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ before the step

    internal static void Before(World server, EntityQuery queues)
    {
        if (_read) Forget();   // read for a step that did not come: not used
        if (_broken || server != _world || queues.IsEmptyIgnoreFilter) return;
        try
        {
            using (AIFrameProf.S("bag.ledger"))   // with the wait for the jobs that fill the queue
            {
                var em = server.EntityManager;
                var singleton = queues.GetSingletonEntity();
                var queue = em.GetBuffer<InventoryChangeBuffer>(singleton, true);
                var crafts = em.GetBuffer<CraftBuffer>(singleton, true);
                if (queue.Length == 0 && crafts.Length == 0) return;
                foreach (var b in Bags) { b.Moves = b.Crafts = 0; b.Craft = null; }
                for (int i = 0; i < queue.Length; i++)
                {
                    var change = queue[i].inventoryChangeData;
                    foreach (var a in AIAgent.All)
                    {
                        var player = AIPlayerSpikeMod.ServerPlayerOf(a);
                        if (player == Entity.Null) continue;
                        if (queue[i].playerEntity == player || change.inventory1 == player || change.entityOrInventory2 == player || change.entityOrInventory3 == player) Bags[a.Index].Moves++;
                        var from = GiverTo(change, player);
                        if (from != Entity.Null && from != player) Take(em, a, player, from, change.position1);
                    }
                    Entity src = change.inventory1;
                    if (src != Entity.Null && AIDeathWatch.Told(server, src, out var o)
                        && o.Grave != Entity.Null && o.Owner != null && em.HasComponent<PickUpItemCD>(src))
                    {
                        Entity host = AIBody.HostEntity(server);
                        if (host != Entity.Null && GiverTo(change, host) == src) TakeHost(em, host, src, change.position1);
                    }
                    if (BossChests.Count > 0) Touch(em, queue, change);
                }
                for (int i = 0; i < crafts.Length; i++)
                {
                    var craft = crafts[i].craftActionData;
                    foreach (var a in AIAgent.All)
                    {
                        var player = AIPlayerSpikeMod.ServerPlayerOf(a);
                        if (player == Entity.Null || crafts[i].playerEntity != player && craft.playerEntity != player) continue;
                        var b = Bags[a.Index];
                        b.Crafts++;
                        if (craft.craftAction == CraftAction.Craft && craft.mainInventoryEntity == player) { if (Open(em, a, player)) b.Craft = craft; }
                        // a recipe set up at a station moves what lies in its slots into the bag first
                        else if ((craft.craftAction == CraftAction.ActivateRecipeSlot || craft.craftAction == CraftAction.SetupCookBookRecipe) && craft.craftingEntity != player) Take(em, a, player, craft.craftingEntity, default);
                    }
                    foreach (var kv in BossChests) if (AIObjects.IsThere(em, kv.Key)) { Step(kv.Key, kv.Value); Held(em, kv.Key, -1, kv.Value.OutOf); }   // the materials come out of the chests near too
                }
                if (!_read) return;
                foreach (var b in Bags) if (b.Player != Entity.Null) Count(em, b.Player, b.Counts.Before);
                if (HostBag.Player != Entity.Null) Count(em, HostBag.Player, HostBag.Counts.Before);
                for (int i = 0; i < _held; i++) { var h = Holders[i]; Count(em, h.E, h.Counts.Before); h.SlotBefore = OutputOf(em, h.E); }
                foreach (var c in BossChests.Values) if (c.Step != null) c.Left.Check(c.Step.Counts, c.Into, c.OutOf);
            }
        }
        catch (Exception e) { Off(e); }
    }

    // The inventory this change would move things out of into the bag; Null: it puts nothing from another inventory into it.
    static Entity GiverTo(in InventoryChangeData d, Entity bag)
    {
        switch (d.inventoryAction)
        {
            case InventoryAction.MoveAmount:
            case InventoryAction.MoveOrDropItem:
            case InventoryAction.MoveOrDropItemIgnoreGuestMode:
            case InventoryAction.MoveOrDropItems:
            case InventoryAction.MoveOrDropAllItems:
            case InventoryAction.MoveOrDropAmount:
            case InventoryAction.MoveInventory:
            case InventoryAction.QuickStack:
                return d.entityOrInventory2 == bag ? d.inventory1 : Entity.Null;
            case InventoryAction.Swap:
                return d.inventory1 == bag ? d.entityOrInventory2 : d.entityOrInventory2 == bag ? d.inventory1 : Entity.Null;
            case InventoryAction.MoveAllOrDropThenTryMove:
                return d.inventory1 == bag ? d.entityOrInventory3 : d.entityOrInventory2 == bag ? d.inventory1 : Entity.Null;
        }
        return Entity.Null;
    }

    // What this change may put into the bosses' chests and take out of them. A move within one inventory changes nothing in it.
    static void Touch(EntityManager em, DynamicBuffer<InventoryChangeBuffer> queue, in InventoryChangeData d)
    {
        bool swap = d.inventoryAction == InventoryAction.Swap, near = d.inventoryAction == InventoryAction.QuickStackToNearbyChests, back = d.inventoryAction == InventoryAction.MoveAllOrDropThenTryMove;
        foreach (var kv in BossChests)
        {
            var chest = kv.Key; var c = kv.Value;
            bool first = d.inventory1 == chest, second = d.entityOrInventory2 == chest, third = d.entityOrInventory3 == chest;
            if (!first && !second && !third && !near || first && second || !AIObjects.IsThere(em, chest)) continue;
            Step(chest, c);
            if (near && !first) Held(em, d.inventory1, -1, c.Into);
            if (second)
            {
                Held(em, d.inventory1, SlotOf(queue, d.inventory1, FromSlot(d)), c.Into);
                if (swap) Held(em, chest, SlotOf(queue, chest, d.index2), c.OutOf);
            }
            if (first)
            {
                Held(em, chest, SlotOf(queue, chest, FromSlot(d)), c.OutOf);
                if (swap) Held(em, d.entityOrInventory2, SlotOf(queue, d.entityOrInventory2, d.index2), c.Into);
                if (back) Held(em, d.entityOrInventory3, SlotOf(queue, d.entityOrInventory3, d.index4), c.Into);
            }
            if (third) Held(em, chest, SlotOf(queue, chest, d.index4), c.OutOf);
        }
    }
    static void Step(Entity chest, Chest c) { if (c.Step == null) c.Step = Hold(chest); }
    // the one slot of inventory1 this change takes from; -1: more than one, or not known
    static int FromSlot(in InventoryChangeData d)
    {
        switch (d.inventoryAction)
        {
            case InventoryAction.Swap:
            case InventoryAction.MoveAmount:
            case InventoryAction.MoveOrDropItem:
            case InventoryAction.MoveOrDropItemIgnoreGuestMode:
            case InventoryAction.MoveOrDropAmount:
            case InventoryAction.MoveAllOrDropThenTryMove:
            case InventoryAction.DropItem:
            case InventoryAction.DropAllItemsAt:
                return d.index1;
        }
        return -1;
    }
    // a slot holds in this step what it holds now only when no other change of the queue touches its inventory; -1: any of its items
    static int SlotOf(DynamicBuffer<InventoryChangeBuffer> queue, Entity inventory, int slot)
    {
        int n = 0;
        for (int i = 0; i < queue.Length; i++)
        {
            var d = queue[i].inventoryChangeData;
            if (d.inventory1 == inventory || d.entityOrInventory2 == inventory || d.entityOrInventory3 == inventory) n++;
        }
        return n > 1 ? -1 : slot;
    }
    // the item in a slot, every item of the inventory for -1
    static void Held(EntityManager em, Entity inventory, int slot, HashSet<(int id, int variation)> into)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(inventory)) return;
        var slots = em.GetBuffer<ContainedObjectsBuffer>(inventory, true);
        for (int i = Math.Max(0, slot); i < slots.Length && (slot < 0 || i == slot); i++)
            if (slots[i].objectID != ObjectID.None) into.Add(((int)slots[i].objectID, slots[i].variation));
    }

    static void Take(EntityManager em, AIAgent a, Entity player, Entity from, float3 at)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(from) || !Open(em, a, player)) return;
        var b = Bags[a.Index];
        foreach (var x in b.From) if (x.E == from) return;
        var h = Hold(from);
        h.At = at; b.From.Add(h);
    }
    static void TakeHost(EntityManager em, Entity host, Entity from, float3 at)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(from) || !em.HasBuffer<ContainedObjectsBuffer>(host)) return;
        if (HostBag.Player == Entity.Null) { HostBag.Player = host; HostBag.Counts.Clear(); _read = true; }
        else if (HostBag.Player != host) return;
        foreach (var x in HostBag.From) if (x.E == from) return;
        var h = Hold(from);
        h.At = at; HostBag.From.Add(h);
    }
    // the character's bag is counted in this step; false: it has none
    static bool Open(EntityManager em, AIAgent a, Entity player)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var b = Bags[a.Index];
        if (b.Player == Entity.Null) { b.Player = player; b.Counts.Clear(); _read = true; }
        return true;
    }
    // a holder counted in this step, once
    static Holder Hold(Entity e)
    {
        for (int i = 0; i < _held; i++) if (Holders[i].E == e) return Holders[i];
        if (_held == Holders.Count) Holders.Add(new Holder());
        var h = Holders[_held++]; h.E = e; h.Counts.Clear(); _read = true;
        return h;
    }

    // what the output slot of a station that works on its own holds; id 0: nothing, or no such station
    static (int id, int variation, int n) OutputOf(EntityManager em, Entity e)
    {
        if (!em.HasComponent<CraftingCD>(e) || em.HasComponent<PlayerGhost>(e)) return default;
        var c = em.GetComponentData<CraftingCD>(e);
        var slots = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        if (!CraftingCD.IsProcessAutoCrafter(c.craftingType) || c.craftingOutputsInInputSlot || c.outputSlotIndex < 0 || c.outputSlotIndex >= slots.Length) return default;
        var o = slots[c.outputSlotIndex];
        return o.objectID == ObjectID.None ? default : ((int)o.objectID, o.variation, AIInventory.Quantity(o));
    }

    // every item in the inventory by id and variation; one that does not stack counts one a slot (its amount is its wear)
    static void Count(EntityManager em, Entity e, Dictionary<(int id, int variation), int> into)
    {
        var slots = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        for (int i = 0; i < slots.Length; i++)
        {
            var o = slots[i];
            if (o.objectID == ObjectID.None) continue;
            var key = ((int)o.objectID, o.variation);
            into.TryGetValue(key, out int n);
            into[key] = n + AIInventory.Quantity(o);
        }
    }

    // ------------------------------------------------------------------ after the step

    internal static void After(World server)
    {
        if (!_read) return;
        try
        {
            if (server != _world) return;
            using (AIFrameProf.S("bag.ledger"))
            {
                var em = server.EntityManager;
                foreach (var b in Bags) if (b.Player != Entity.Null) Again(em, b.Player, b.Counts);
                if (HostBag.Player != Entity.Null) Again(em, HostBag.Player, HostBag.Counts);
                for (int i = 0; i < _held; i++) { var h = Holders[i]; Again(em, h.E, h.Counts); if (!h.Counts.Lost) h.SlotAfter = OutputOf(em, h.E); }
                foreach (var a in AIAgent.All)
                {
                    var b = Bags[a.Index];
                    if (b.Player == Entity.Null || b.Counts.Lost) continue;
                    using (AIAgent.Enter(a)) Tell(server, a, b);
                }
                if (HostBag.Player != Entity.Null && !HostBag.Counts.Lost)
                {
                    var hrows = AIBagMatch.Settle(HostBag.Counts, HostBag.From.ConvertAll(h => h.Counts));
                    if (hrows.Count > 0)
                    {
                        var horigins = ResolvePartInAndFellAgain(server, em, HostBag, hrows, out _);
                        NotifyOtherGravePickups(server, em, null, AIBody.HostName(), HostBag.Player, HostBag, hrows, horigins);
                    }
                }
                for (int i = 0; i < _held; i++) AIDeathWatch.Taken(server, Holders[i].E, Holders[i].Counts);
                Spent();
            }
        }
        catch (Exception e) { Off(e); }
        finally { Forget(); }
    }

    static void Again(EntityManager em, Entity e, AIBagMatch.Side side)
    {
        if (em.Exists(e) && em.HasBuffer<ContainedObjectsBuffer>(e)) Count(em, e, side.After); else side.Lost = true;
    }

    // what this step took out of the bosses' chests is theirs no more; one with nothing left of it is a chest like any other
    static void Spent()
    {
        List<Entity> done = null;
        foreach (var kv in BossChests)
        {
            if (kv.Value.Step == null) continue;
            kv.Value.Left.Settle(kv.Value.Step.Counts);
            kv.Value.RewardLeft?.Settle(kv.Value.Step.Counts);
            if (kv.Value.Left.Kinds == 0 && (kv.Value.RewardLeft == null || kv.Value.RewardLeft.Kinds == 0))
                (done ?? (done = new List<Entity>())).Add(kv.Key);
        }
        if (done != null) foreach (var e in done) BossChests.Remove(e);
    }

    // The origin of what each holder gave, and what fell again of it. mixed: why an origin settled is none now.
    static List<AIDeathWatch.Origin> ResolvePartInAndFellAgain(World server, EntityManager em, Bag b, List<AIBagMatch.Row> rows, out string[] mixed)
    {
        var origins = new List<AIDeathWatch.Origin>(b.From.Count); mixed = new string[b.From.Count];
        for (int i = 0; i < b.From.Count; i++) origins.Add(AIDeathWatch.TryOrigin(server, b.From[i].E, b.From[i].Counts, out var o, out mixed[i]) ? o : null);
        foreach (var r in rows)
        {
            if (r.Lost == null || r.Out <= r.In) continue;
            AIBagMatch.PartIn(r, (i, j) => origins[i] != null && origins[j] != null && AIDeathWatch.Origin.Same(origins[i], origins[j]));
            var fell = new List<(float x, float z, int n, AIDeathWatch.Origin of)>();
            for (int i = 0; i < b.From.Count; i++)
                if (r.Lost[i] > 0 && em.Exists(b.From[i].E) && em.HasComponent<PickUpItemCD>(b.From[i].E))
                    fell.Add((b.From[i].At.x, b.From[i].At.z, r.Lost[i], origins[i]));
            if (fell.Count > 0) AIDeathWatch.FellAgain(server, r.Item, r.Out - r.In, fell);
        }
        return origins;
    }

    static void Tell(World server, AIAgent a, Bag b)
    {
        var em = server.EntityManager;
        var sides = b.From.ConvertAll(h => h.Counts);
        var rows = AIBagMatch.Settle(b.Counts, sides);
        if (rows.Count == 0 && !b.From.Exists(h => !h.Counts.Lost && AIDeathWatch.GraveOwner(em, h.E) == a && !Opened.ContainsKey(h.E))) return;
        var origins = ResolvePartInAndFellAgain(server, em, b, rows, out var mixed);
        foreach (var r in rows)   // left out: why a holder that gave some of it has no origin now
        {
            if (r.Gave != null || r.Lost == null) continue;
            for (int i = 0; i < r.Lost.Length; i++) if (r.Lost[i] > 0 && mixed[i] != "") r.Why += "; " + mixed[i];
        }
        var said = new string[rows.Count];   // each recorded item's source, or why it has none
        var got = new Dictionary<string, Got>(StringComparer.Ordinal);
        Dictionary<Entity, (AIDeathWatch.Origin from, Dictionary<string, int> back)> picked = null;
        for (int i = 0; i < b.From.Count; i++)
        {
            var h = b.From[i];
            if (h.Counts.Lost) continue;
            bool grave = AIDeathWatch.GraveOwner(em, h.E) == a;
            var origin = origins[i]; bool dropped = origin != null && origin.Owner == a;
            if (!grave && !dropped)
            {
                for (int k = 0; k < rows.Count; k++)
                {
                    if (rows[k].Gave == null || rows[k].Gave[i] <= 0) continue;
                    var from = SourceOf(server, em, a, h, rows[k].Item, rows[k].Gave[i], origin, mixed[i], out string why);
                    if (from != null) Add(got, Name(rows[k].Item), from, rows[k].Gave[i]);
                    said[k] = Also(said[k], from != null ? from.ToString() : "no source: " + why);
                }
                continue;
            }
            var gave = AIBagMatch.GaveOf(rows, i);
            var back = Named(gave);
            for (int k = 0; k < rows.Count; k++) if (gave.ContainsKey(rows[k].Item)) said[k] = Also(said[k], "own grave");
            if (grave) { if (back.Count > 0 || !Opened.ContainsKey(h.E)) Open(server, em, b.Player, h, back); }
            else if (back.Count > 0)
            {
                if (picked == null) picked = new Dictionary<Entity, (AIDeathWatch.Origin, Dictionary<string, int>)>();
                if (!picked.TryGetValue(origin.Grave, out var p)) picked[origin.Grave] = p = (origin, new Dictionary<string, int>(StringComparer.Ordinal));
                foreach (var kv in back) { p.back.TryGetValue(kv.Key, out int n); p.back[kv.Key] = n + kv.Value; }
            }
        }
        if (b.From.Count == 0 && b.Craft.HasValue)
        {
            string why = null;
            var craft = b.Craft.Value;
            if (b.Moves > 0) why = "something else moved in the same step";
            else if (b.Crafts > 1) why = "more than one craft in the same step";
            else if (!AIBagMatch.Made(b.Counts, (int)craft.objectId, craft.amount, out var item, out int n)) why = "the bag did not gain what was asked for";
            else
            {
                var from = MadeAt(em, b.Player, craft.craftingEntity);
                if (from == null) why = "its station could not be read";
                else { Add(got, Name(item), from, n); said[rows.FindIndex(r => r.Item == item)] = from.ToString(); }
            }
            if (why != null) for (int k = 0; k < rows.Count; k++) if (rows[k].In > 0) said[k] = "no source: " + why;
        }
        foreach (var g in got)
        {
            long id = AIExperience.ItemFrom(server, b.Player, g.Value.Item, g.Value.N, g.Value.From);
            string note = id > 0 ? ", e:" + id : id == 0 ? ", written before" : ", not written";
            for (int k = 0; k < rows.Count; k++) if (said[k] != null && Name(rows[k].Item) == g.Value.Item && said[k].Contains(g.Value.From.ToString())) said[k] += note;
        }
        if (rows.Count > 0) Log(em, a, b, rows, said);
        NotifyOtherGravePickups(server, em, a, a.Name, b.Player, b, rows, origins);
        if (picked == null) return;
        foreach (var p in picked.Values)
        {
            Opened.TryGetValue(p.from.Grave, out var o);
            AIExperience.DownBack(server, b.Player, o.Down ?? AIVitals.DownKeyOf(p.from.Grave), o.Key, p.from.From.Tile, "pickup", null, p.back, null);
        }
    }

    // Notifies real-time pickup reporting when an AI or the host picks up ground items dropped from another player's grave.
    static void NotifyOtherGravePickups(World server, EntityManager em, AIAgent pickerAi, string pickerName, Entity pickerEntity, Bag b, List<AIBagMatch.Row> rows, List<AIDeathWatch.Origin> origins)
    {
        if (b.From.Count == 0 || rows == null || rows.Count == 0 || origins == null) return;
        Dictionary<Entity, (AIDeathWatch.Origin origin, Dictionary<string, int> items)> byGrave = null;
        for (int i = 0; i < b.From.Count; i++)
        {
            var h = b.From[i];
            if (h.Counts.Lost || !em.Exists(h.E) || !em.HasComponent<PickUpItemCD>(h.E)) continue;
            var origin = origins[i];
            if (origin == null || origin.Grave == Entity.Null || origin.Owner == pickerAi) continue;
            var gave = AIBagMatch.GaveOf(rows, i);
            if (gave.Count == 0) continue;
            foreach (var kv in gave)
            {
                string itemName = Name(kv.Key);
                if (itemName == AIDownLossRules.GraveItem || kv.Value <= 0) continue;
                if (byGrave == null) byGrave = new Dictionary<Entity, (AIDeathWatch.Origin, Dictionary<string, int>)>();
                if (!byGrave.TryGetValue(origin.Grave, out var entry))
                    byGrave[origin.Grave] = entry = (origin, new Dictionary<string, int>(StringComparer.Ordinal));
                entry.items.TryGetValue(itemName, out int prev);
                entry.items[itemName] = prev + kv.Value;
            }
        }
        if (byGrave == null) return;
        foreach (var kv in byGrave)
        {
            try
            {
                AIPlanner.OnOtherGravePicked(server, pickerAi, pickerName, pickerEntity,
                    kv.Value.origin.Owner, kv.Value.origin.From?.Name ?? "", kv.Key, kv.Value.origin.From?.Tile, kv.Value.items);
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("bag ledger: other-grave pickup notification failed", e);
            }
        }
    }

    // Where an item this holder gave comes from, as far as it is confirmed; null: why not.
    static AIItemSource SourceOf(World server, EntityManager em, AIAgent a, Holder h, (int id, int variation) item, int n, AIDeathWatch.Origin origin, string mixed, out string why)
    {
        why = "";
        if (em.HasComponent<PickUpItemCD>(h.E))
        {
            if (origin == null) why = mixed != "" ? mixed : "not seen where it fell from";
            else if (!origin.SeenBy(a)) why = "did not see " + origin.From + " go";
            else return origin.From;
            return null;
        }
        if (em.HasComponent<PlayerGraveCD>(h.E)) { why = "someone else's grave"; return null; }
        if (em.HasComponent<PlayerGhost>(h.E)) { why = "another's bag"; return null; }
        string name = em.HasComponent<ObjectDataCD>(h.E) ? em.GetComponentData<ObjectDataCD>(h.E).objectID.ToString() : "";
        var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(h.E).Position); var tile = new[] { t.x, t.y };
        if (em.HasComponent<CraftingCD>(h.E))
        {
            bool output = h.SlotBefore.id == item.id && h.SlotBefore.variation == item.variation;
            int left = h.SlotAfter.id == item.id && h.SlotAfter.variation == item.variation ? h.SlotAfter.n : 0;
            if (output && h.SlotBefore.n - left == n) return new AIItemSource { K = AIItemSource.Make, Name = name, Tile = tile };
            why = "not out of the output slot of " + name;
            return null;
        }
        if (BossChests.TryGetValue(h.E, out var c) && c.Left.Has(item) && c.Of.SeenBy(a)) return c.Of.From;
        if (c != null || em.HasComponent<InventoryAutoTransferEnabledCD>(h.E) && !em.HasBuffer<CanCraftObjectsBuffer>(h.E) && !em.HasComponent<EnemyCD>(h.E)) return new AIItemSource { K = AIItemSource.Chest, Name = name, Tile = tile };
        why = name + " is no chest and no station";
        return null;
    }

    // a craft with no station is made by hand, where the character stands; null: its station is not there to read
    static AIItemSource MadeAt(EntityManager em, Entity player, Entity station)
    {
        bool hand = station == Entity.Null || station == player;
        if (!hand && (!em.Exists(station) || !em.HasComponent<ObjectDataCD>(station) || !em.HasComponent<LocalTransform>(station))) return null;
        var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(hand ? player : station).Position);
        return new AIItemSource { K = AIItemSource.Make, Name = hand ? AIItemSource.Hand : em.GetComponentData<ObjectDataCD>(station).objectID.ToString(), Tile = new[] { t.x, t.y } };
    }

    static void Add(Dictionary<string, Got> got, string item, AIItemSource from, int n)
    {
        string key = from.Key(item);
        if (!got.TryGetValue(key, out var g)) { got[key] = new Got { Item = item, From = from, N = n }; return; }
        g.N += n;
        if (g.From.Tile != null && g.From.TileWith(from) == null)   // two of a kind that went at different places
            g.From = new AIItemSource { K = from.K, Name = from.Name, Via = from.Via, Foe = from.Foe };
    }
    static string Also(string said, string more) => said == null ? more : said.Contains(more) ? said : said + " + " + more;
    static string Name((int id, int variation) item) => ((ObjectID)item.id).ToString();

    // the character's own grave was opened: what it held, what came into the bag and what stayed in it (it falls when the grave breaks)
    static void Open(World server, EntityManager em, Entity player, Holder grave, Dictionary<string, int> back)
    {
        var had = Named(grave.Counts.Before);
        if (had.Count == 0) return;
        var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(grave.E).Position);
        string down = AIVitals.DownKeyOf(grave.E);
        Opened[grave.E] = new Opening { Down = down, Key = AIExperience.DownBack(server, player, down, null, new[] { t.x, t.y }, "open", had, back, Named(grave.Counts.After)) };
    }

    static Dictionary<string, int> Named(Dictionary<(int id, int variation), int> counts)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in counts) Add(d, kv.Key, kv.Value);
        return d;
    }
    static void Add(Dictionary<string, int> d, (int id, int variation) item, int n)
    {
        string k = Name(item);
        d.TryGetValue(k, out int c); d[k] = c + n;
    }

    static void Log(EntityManager em, AIAgent a, Bag b, List<AIBagMatch.Row> rows, string[] said)
    {
        var from = new StringBuilder(); var ok = new StringBuilder(); var no = new StringBuilder();
        foreach (var h in b.From)
        {
            string kind = em.Exists(h.E) && em.HasComponent<ObjectDataCD>(h.E) ? em.GetComponentData<ObjectDataCD>(h.E).objectID.ToString() : "?";
            from.Append(from.Length > 0 ? ", " : "").Append(kind).Append(' ').Append(h.E.Index).Append(':').Append(h.E.Version);
        }
        if (b.From.Count == 0) from.Append("a craft");
        for (int k = 0; k < rows.Count; k++)
        {
            var r = rows[k];
            string item = Name(r.Item) + (r.Item.variation != 0 ? "#v" + r.Item.variation : "");
            if (r.Gave != null || said[k] != null) ok.Append(ok.Length > 0 ? ", " : "").Append(item).Append(' ').Append(r.In).Append(r.Out > r.In ? " of " + r.Out : "").Append(said[k] != null ? " (" + said[k] + ")" : "");
            else no.Append(no.Length > 0 ? ", " : "").Append(item).Append(" out ").Append(r.Out).Append(" in ").Append(r.In).Append(" (").Append(r.Why).Append(')');
        }
        AIPlayerSpikeMod.Log($"BAG: {a.Name} from {from}: recorded [{ok}]{(no.Length > 0 ? $", left out [{no}]" : "")}");
    }
}
