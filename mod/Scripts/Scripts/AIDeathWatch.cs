// AIDeathWatch — read on the server from what died, in the watch system of AIFacilityDeath.cs (every tick, just before the loot drops):
//   bosses   where and when a boss died, in the tick its destroyed flag goes on (the same moment for every character), and each
//            character's own moment then
//   drops    which item on the ground fell out of which dead thing. Looked for: an enemy or a boss a character sees die, an object or a
//            tile a character's skill set out to break, the grave of an AI character or of the host. Until such a thing has dropped, the
//            places its things fall in, the things it can drop and the items already lying on the ground are read; an item first seen in
//            the three ticks from then on is weighed against everything that finished dropping meanwhile (AILootMatch), and kept with its
//            origin, what it holds and its tile when that is settled; one a player threw down is no drop. What a thing can drop only rules
//            out; it is told to no one.
//   again    what a bag had no room for falls again, as a new thing on the ground in the next tick (FellAgain, told by AIBagLedger): it
//            keeps the origin of the thing picked up (AILootMatch.Refall)
//   merged   the game merges things of one item lying on one tile into one. One picked up holding more than it was kept with has an
//            origin only when the things of its item gone from its tile without being picked up make up the rest and their origins fit
//            (AILootMatch.Laid, TryOrigin); what a bag took from is forgotten (Taken). A thing gone is kept while one of its item is on its tile.
//   chests   the chest a boss left, with what it holds as it appears (AIBagLedger keeps it); one that stood there before is not it
// Everything of one tick is read once: the dead (listed by the system for the facilities too), the items on the ground, and a loot table
// once a world. The ground is read only while a thing looked for is awaited or has just dropped, and when a thing falls again. Reads the
// world only. A failure here or in the bag ledger turns both off for the world and leaves the facilities' going.
using System;
using System.Collections.Generic;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIDeathWatch
{
    const float KeepSec = 60f;   // a kill is confirmed within 10 s

    // At: Time.realtimeSinceStartup. Moments: each character's own then, by AIAgent.Index (null: not in the world)
    internal struct BossDeath { public float3 Pos; public long Unix; public float At; public ExpMoment[] Moments; }

    const int DropTicks = 3;        // the ticks from the one its drop is seen done in: what fell is on the ground in the first
    const int WaitTicks = 200;      // a thing that has not dropped by then is let go
    const float AroundTiles = 2f;   // an item with no origin is counted beside the things that dropped this near
    const int TargetsKept = 8;      // the last things each character set out to break

    /// <summary>What an item on the ground fell out of.</summary>
    internal sealed class Origin
    {
        public AIItemSource From;
        public int Seen;                       // the characters that saw it die, a bit for each AIAgent.Index
        public Entity Grave; public AIAgent Owner;   // a grave: the entity, and whose it is (null: the host's); From.Name is the owner's name
        public bool SeenBy(AIAgent a) => (Seen & 1 << a.Index) != 0;
        public static bool Same(Origin a, Origin b) => a == b || a.Grave == b.Grave && a.Seen == b.Seen && a.From.Foe == b.From.Foe && a.From.ToString() == b.From.ToString();
        /// <summary>Things of both can be told of one origin: the same grave (or none) and sources that fit.</summary>
        public static bool Fits(Origin a, Origin b) => a.Grave == b.Grave && a.From.Fits(b.From);
        /// <summary>One origin for both: the source with the tile when it is the same, and who saw both go.</summary>
        public static Origin Together(Origin a, Origin b) => new Origin { From = a.From.With(b.From), Seen = a.Seen & b.Seen, Grave = a.Grave, Owner = a.Owner };
    }

    // a dead thing whose drop is awaited, or was seen within DropTicks
    sealed class Fall
    {
        public Entity Dead;
        public Origin Of;   // null: not looked for, weighed as another thing an item can have come from
        public float3 Pos;
        public readonly AILootMatch.Dead Loot = new AILootMatch.Dead();
        public ObjectID Chest; public int2 ChestTile;   // a boss: the chest it leaves (None: none, or done with)
        public readonly List<Entity> Stood = new List<Entity>();   // the chests of that kind there before it dropped
        public int Since, Dropped = -1;     // rounds: first seen dead, first seen done dropping
        public int Known, Unknown, Late;    // items on the ground told to be its own / near it with no origin; the most ticks one came after the drop
        public string Note = "";
    }

    // a thing a character's skill set out to break: an entity, or the tile of one type at a place
    struct Target { public int Agent; public Entity E; public int2 Tile; public TileType Type; }

    static World _world;
    static bool _broken;   // an exception seen in this world: off until the world changes
    static int _round;     // server ticks
    static bool _lying;    // the items on the ground were read in the last round, or after it (FellAgain)
    static readonly Dictionary<Entity, BossDeath> Bosses = new Dictionary<Entity, BossDeath>();
    static readonly HashSet<Entity>[] DeadIn = { new HashSet<Entity>(), new HashSet<Entity>() };    // the dead of this round and of the last, by _round & 1
    static readonly HashSet<Entity>[] LyingIn = { new HashSet<Entity>(), new HashSet<Entity>() };   // the items on the ground, the same way
    static readonly List<Fall> Falls = new List<Fall>();
    static readonly HashSet<Entity> Followed = new HashSet<Entity>();   // the dead of Falls
    static readonly List<Target> Targets = new List<Target>();
    static readonly AILootMatch.Laid<Entity, Origin> Origins = new AILootMatch.Laid<Entity, Origin>(Origin.Fits, Origin.Together);   // by item on the ground
    static readonly Dictionary<(int id, int variation), AILootMatch.Refall<Entity, Origin>> Again = new Dictionary<(int, int), AILootMatch.Refall<Entity, Origin>>();   // what fell again since the last round
    static readonly Dictionary<(int id, int variation, int table, int flags), HashSet<(int id, int variation)>> Drops = new Dictionary<(int, int, int, int), HashSet<(int, int)>>();   // what a kind can drop
    static readonly Dictionary<int, HashSet<(int id, int variation)>> Tables = new Dictionary<int, HashSet<(int, int)>>();   // by loot table
    static readonly Dictionary<(int tileset, TileType type), (int id, int variation)> TileItems = new Dictionary<(int, TileType), (int, int)>();   // the item of a tile; id 0: none
    static readonly List<AILootMatch.Dead> Weighed = new List<AILootMatch.Dead>();   // this round's candidates, WeighedOf[i] the fall of Weighed[i]
    static readonly List<Fall> WeighedOf = new List<Fall>();
    static readonly List<int> Fit = new List<int>();

    internal static void Tick(World server, NativeArray<Entity> dead, EntityQuery ground, EntityQuery holders)
    {
        if (server != _world) { _world = server; _broken = false; Clear(); }
        if (_broken) return;
        try { using (AIFrameProf.S("death.watch")) ReadDrops(server, dead, ground, holders); }
        catch (Exception e)
        {
            Stop(server); AIBagLedger.Stop(server);
            AIPlayerSpikeMod.LogError("death watch: failed; it and the bag ledger are off for this world", e);
        }
    }

    /// <summary>Off for this world (this reading or the bag ledger failed: what one tells the other is not whole any more).</summary>
    internal static void Stop(World server) { _world = server; _broken = true; Clear(); }

    static void Clear()
    {
        _round = 0; Bosses.Clear(); foreach (var d in DeadIn) d.Clear(); Rest();
        Targets.Clear(); Origins.Clear(); Drops.Clear(); Tables.Clear(); TileItems.Clear();
    }
    // nothing followed any more
    static void Rest() { Falls.Clear(); Followed.Clear(); Weighed.Clear(); WeighedOf.Clear(); Again.Clear(); foreach (var l in LyingIn) l.Clear(); _lying = false; }

    static void Died(World server, EntityManager em, Entity boss)
    {
        if (Bosses.ContainsKey(boss)) return;
        Forget();
        var moments = new ExpMoment[AIAgent.All.Length];
        foreach (var a in AIAgent.All)
        {
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p != Entity.Null && em.Exists(p)) using (AIAgent.Enter(a)) moments[a.Index] = AIExperience.MomentHeld(server, p);
        }
        Bosses[boss] = new BossDeath { Pos = em.GetComponentData<LocalTransform>(boss).Position, Unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), At = Time.realtimeSinceStartup, Moments = moments };
    }

    static void Forget()
    {
        float now = Time.realtimeSinceStartup;
        List<Entity> old = null;
        foreach (var kv in Bosses) if (now - kv.Value.At > KeepSec) (old ?? (old = new List<Entity>())).Add(kv.Key);
        if (old != null) foreach (var e in old) Bosses.Remove(e);
    }

    /// <summary>Where and when this boss died, when its death was read in this world within the last KeepSec.</summary>
    internal static bool TryBoss(World server, Entity boss, out BossDeath death)
    {
        death = default;
        return server == _world && Bosses.TryGetValue(boss, out death) && Time.realtimeSinceStartup - death.At <= KeepSec;
    }

    // ------------------------------------------------------------------ whose grave

    /// <summary>The AI character in the world whose grave this is; null: no grave, or someone else's.</summary>
    internal static AIAgent GraveOwner(EntityManager em, Entity e)
    {
        if (!em.HasComponent<PlayerGraveCD>(e)) return null;
        foreach (var a in AIAgent.All)
        {
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p != Entity.Null && em.Exists(p) && AIGrave.IsOwnGrave(em, p, e)) return a;
        }
        return null;
    }

    // The name of the AI character in the world (ai) or of the host (ai null) whose grave this is; "": someone else's, or not known.
    static string OwnerName(World server, EntityManager em, Entity grave, out AIAgent ai)
    {
        ai = GraveOwner(em, grave);
        if (ai != null) return ai.Name;
        var host = AIBody.HostEntity(server);
        return host != Entity.Null && AIGrave.IsOwnGrave(em, host, grave) ? AIBody.HostName() : "";
    }

    // ------------------------------------------------------------------ what a skill set out to break

    /// <summary>The acting character's skill set out to break this object / the tile of this type here.</summary>
    internal static void Breaking(Entity target) => Aim(new Target { E = target });
    internal static void Breaking(int2 tile, TileType type) => Aim(new Target { Tile = tile, Type = type });
    static void Aim(Target t)
    {
        t.Agent = AIAgent.Cur.Index;
        Targets.RemoveAll(x => x.Agent == t.Agent && x.E == t.E && x.Tile.Equals(t.Tile) && x.Type == t.Type);
        Targets.Add(t);
        int first = -1, n = 0;
        for (int i = 0; i < Targets.Count; i++) if (Targets[i].Agent == t.Agent) { n++; if (first < 0) first = i; }
        if (n > TargetsKept) Targets.RemoveAt(first);
    }
    static bool Aimed(EntityManager em, Entity e, float3 pos)
    {
        if (Targets.Count == 0) return false;
        bool tile = em.HasComponent<TileCD>(e);
        var type = tile ? em.GetComponentData<TileCD>(e).tileType : TileType.none;
        var at = AIBody.TileOf(pos);
        foreach (var t in Targets) if (t.E != Entity.Null ? t.E == e : tile && t.Type == type && t.Tile.Equals(at)) return true;
        return false;
    }

    // ------------------------------------------------------------------ what fell out of what

    /// <summary>The origin an item on the ground was told, whatever merged into it since.</summary>
    internal static bool Told(World server, Entity item, out Origin origin) { origin = null; return server == _world && Origins.Told(item, out origin); }

    /// <summary>What an item on the ground fell out of, when that was settled, read as it is picked up (side: its counts in that step).
    /// why: what leaves one with an origin settled none ("" for the others).</summary>
    internal static bool TryOrigin(World server, Entity item, AIBagMatch.Side side, out Origin origin, out string why)
    {
        origin = null; why = "";
        if (server != _world) return false;
        origin = Origins.Picked(item, side, OnGround(server.EntityManager), out why);
        return origin != null;
    }

    /// <summary>A bag took from this item on the ground in the step just counted (side): the game takes it away, so it is no thing merged.</summary>
    internal static void Taken(World server, Entity item, AIBagMatch.Side side)
    {
        if (server == _world) Origins.Taken(item, side, OnGround(server.EntityManager));
    }

    // an item is on the ground while it is there and not marked destroyed: one emptied into another goes some time after its mark. One a
    // bag took from is marked after the bag ledger has read the step (DestroyIfInventoryEmptySystem).
    static Func<Entity, bool> OnGround(EntityManager em) => e => AIObjects.IsThere(em, e) && !AIObjects.IsDestroyed(em, e);

    /// <summary>fell of an item picked up from the ground fell again, out of things that lay at these places and gave up n each: looked for in
    /// the next round among what is not on the ground now. With no origin known it is only kept from being weighed as a drop.</summary>
    internal static void FellAgain(World server, (int id, int variation) item, int fell, List<(float x, float z, int n, Origin of)> from)
    {
        if (!_lying)
        {
            if (from.TrueForAll(f => f.of == null)) return;
            var now = LyingIn[_round & 1];
            using (var ents = AIReadQuery<PickUpItemCD>.Of(server).ToEntityArray(Allocator.Temp)) foreach (var e in ents) now.Add(e);
            _lying = true;
        }
        if (!Again.TryGetValue(item, out var again)) Again[item] = again = new AILootMatch.Refall<Entity, Origin>(Origin.Same);
        again.Add(fell, from);
    }

    static void ReadDrops(World server, NativeArray<Entity> dead, EntityQuery ground, EntityQuery holders)
    {
        _round++;
        var now = DeadIn[_round & 1]; var before = DeadIn[_round + 1 & 1];
        if (dead.Length == 0 && Falls.Count == 0 && Again.Count == 0) { if (now.Count > 0) now.Clear(); if (before.Count > 0) before.Clear(); return; }
        var em = server.EntityManager;
        now.Clear();
        bool found = false;
        foreach (var e in dead)
        {
            now.Add(e);
            if (before.Contains(e)) continue;
            if (em.HasComponent<BossCD>(e)) Died(server, em, e);
            if (!ToDrop(em, e) || On<DontDropLootCD>(em, e)) continue;
            var of = OriginOf(server, em, e);
            if (of == null) continue;
            Follow(e, of); found = true;
        }
        if (found || Again.Count > 0) Forget(em);
        if (Falls.Count == 0) { if (Again.Count > 0) { Lying(em, ground); Rest(); } return; }
        foreach (var e in dead)   // the others that drop meanwhile
            if (!Followed.Contains(e) && ToDrop(em, e) && !em.HasComponent<PickUpItemCD>(e)) Follow(e, null);
        for (int i = Falls.Count - 1; i >= 0; i--)
        {
            var f = Falls[i];
            if (f.Dropped >= 0) continue;
            bool there = AIObjects.IsThere(em, f.Dead);
            if (there && FinishedDropping(em, f.Dead)) f.Dropped = _round;
            else if (there && _round - f.Since <= WaitTicks) { Read(server, em, f); f.Stood.Clear(); if (f.Of != null && f.Chest != ObjectID.None) ChestsAt(em, holders, f, f.Stood); }
            else
            {
                if (f.Of != null) AIPlayerSpikeMod.Log($"DROP: {f.Of.From} {Mark(f.Dead)}: let go, {(there ? "it has not dropped" : "it went before it dropped")}");
                Followed.Remove(f.Dead); Falls.RemoveAt(i);
            }
        }
        Weighed.Clear(); WeighedOf.Clear();
        foreach (var f in Falls) if (f.Dropped >= 0) { Weighed.Add(f.Loot); WeighedOf.Add(f); }
        foreach (var f in Falls) if (f.Dropped >= 0 && f.Chest != ObjectID.None) FindChest(server, em, holders, f);
        Lying(em, ground);
        Finish();
    }

    // The items of the ground now; one that was not there in the last round is one that fell again, or weighed against what dropped lately.
    static void Lying(EntityManager em, EntityQuery ground)
    {
        var now = LyingIn[_round & 1]; var before = LyingIn[_round + 1 & 1];
        now.Clear();
        using (var ents = ground.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                now.Add(e);
                if (!_lying || before.Contains(e) || Weighed.Count == 0 && Again.Count == 0 || Origins.Has(e)) continue;
                var held = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                var state = em.GetComponentData<PickUpItemCD>(e).state;
                if (state == PickUpItemState.BlockPickupUntilReEnterStart || state == PickUpItemState.BlockPickupUntilReEnterHasMovedAway) continue;   // marked with the player who threw it down
                if (held.Length == 0 || held[0].objectID == ObjectID.None) continue;
                var at = em.GetComponentData<LocalTransform>(e).Position;
                if (Again.TryGetValue(((int)held[0].objectID, held[0].variation), out var fell) && fell.Back(e, at.x, at.z, AIInventory.Quantity(held[0]))) continue;
                if (Weighed.Count > 0) Weigh(e, at, held[0]);
            }
        _lying = true;
        if (Again.Count > 0) Settle();
    }

    // The new things that fell again out of a full bag get the origins they keep; one line for all.
    static void Settle()
    {
        var said = new List<string>();
        foreach (var kv in Again)
        {
            var kept = kv.Value.Settled();
            foreach (var b in kept) Tell(b.thing, b.of, kv.Key, b.n, new float3(b.x, 0f, b.z));
            said.Add($"{(ObjectID)kv.Key.id} {kv.Value.Fell} ({(kept.Count > 0 ? string.Join(" + ", kept.ConvertAll(k => k.of.From + " " + Mark(k.thing))) : "no origin")})");
        }
        Again.Clear();
        AIPlayerSpikeMod.Log("DROP: fell again out of a full bag: " + string.Join(", ", said));
    }

    static void Weigh(Entity e, float3 at, in ContainedObjectsBuffer item)
    {
        AILootMatch.Match(Weighed, at.x, at.z, ((int)item.objectID, item.variation), Fit, out int one, out string kind);
        var of = one >= 0 ? WeighedOf[one].Of : kind != null ? Together() : null;
        if (of != null)
        {
            Tell(e, of, ((int)item.objectID, item.variation), AIInventory.Quantity(item), at);
            foreach (int i in Fit) { var f = WeighedOf[i]; f.Known++; f.Late = Math.Max(f.Late, _round - f.Dropped); }
            return;
        }
        foreach (var f in WeighedOf)
        {
            if (f.Of == null || math.distancesq(at.xz, f.Pos.xz) > AroundTiles * AroundTiles) continue;
            f.Unknown++;
            if (f.Unknown <= 4) f.Note += (f.Note != "" ? ", " : "") + item.objectID + (Fit.Count > 1 ? " (several could have dropped it)" : Fit.Count == 1 ? " (from " + WeighedOf[Fit[0]].Loot.Kind + ")" : " (nothing that could have dropped it there)");
        }
    }

    // One origin for several of one kind: the kind, the tile when it is the same, and who saw every one of them die.
    static Origin Together()
    {
        var of = WeighedOf[Fit[0]].Of;
        if (of == null) return null;
        for (int i = 1; i < Fit.Count; i++) of = Origin.Together(of, WeighedOf[Fit[i]].Of);
        return of;
    }

    // an item on the ground kept with its origin, holding n of item, at the tile where it lies
    static void Tell(Entity e, Origin of, (int id, int variation) item, int n, float3 at)
    {
        var t = AIBody.TileOf(at);
        Origins.Tell(e, of, item, n, t.x, t.y);
    }

    // Ends the falls whose ticks are over, one line for what they gave; nothing looked for any more: the ground is not read on.
    static void Finish()
    {
        StringBuilder said = null; bool going = false;
        for (int i = Falls.Count - 1; i >= 0; i--)
        {
            var f = Falls[i];
            if (f.Dropped < 0 || _round - f.Dropped < DropTicks - 1) { going |= f.Of != null; continue; }
            Followed.Remove(f.Dead); Falls.RemoveAt(i);
            if (f.Of == null || f.Known + f.Unknown == 0 && f.Note == "" && (f.Of.Grave == Entity.Null || f.Loot.Items.Count == 0)) continue;
            said = said ?? new StringBuilder("DROP: ");
            if (said.Length > 6) said.Append("; ");
            said.Append(f.Of.From).Append(' ').Append(Mark(f.Dead));
            if (f.Of.Grave == Entity.Null) said.Append(" seen by ").Append(Names(f.Of.Seen));
            said.Append(": ").Append(f.Known).Append(" item(s) on the ground are its own");
            if (f.Known > 0) said.Append(" (").Append(f.Late).Append(" tick(s) after the drop was seen)");
            said.Append(", ").Append(f.Unknown).Append(" near it left out");
            if (f.Note != "") said.Append(" [").Append(f.Note).Append(']');
        }
        if (said != null) AIPlayerSpikeMod.Log(said.ToString());
        if (!going) Rest();
    }

    static void Follow(Entity e, Origin of) { Falls.Add(new Fall { Dead = e, Of = of, Since = _round }); Followed.Add(e); }

    static void Forget(EntityManager em) => Origins.Forget(OnGround(em));

    // What this dead thing would be the origin of; null: not looked for.
    static Origin OriginOf(World server, EntityManager em, Entity e)
    {
        if (em.HasComponent<PickUpItemCD>(e)) return null;
        var pos = em.GetComponentData<LocalTransform>(e).Position;
        var t = AIBody.TileOf(pos); var tile = new[] { t.x, t.y };
        if (em.HasComponent<PlayerGraveCD>(e))
        {
            if (!Holds(em, e)) return null;
            string owner = OwnerName(server, em, e, out var ai);
            return owner == "" ? null : new Origin { From = new AIItemSource { K = AIItemSource.Grave, Name = owner, Tile = tile }, Grave = e, Owner = ai, Seen = Seen(em, pos) };
        }
        bool boss = em.HasComponent<BossCD>(e), enemy = boss || em.HasComponent<EnemyCD>(e);
        if (!enemy && !Aimed(em, e, pos)) return null;
        int seen = Seen(em, pos);
        if (seen == 0) return null;
        return new Origin
        {
            Seen = seen,
            From = new AIItemSource { K = boss ? AIItemSource.Boss : enemy ? AIItemSource.Enemy : AIItemSource.Break, Name = em.GetComponentData<ObjectDataCD>(e).objectID.ToString(), Foe = boss ? AIExperience.FoeMark(server, e) : "", Tile = tile },
        };
    }

    static int Seen(EntityManager em, float3 pos)
    {
        int seen = 0; var half = AIVision.HalfExtents();
        foreach (var a in AIAgent.All)
        {
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p != Entity.Null && em.Exists(p) && em.HasComponent<LocalTransform>(p) && AIVision.CanSee(em.GetComponentData<LocalTransform>(p).Position, pos.xz, half)) seen |= 1 << a.Index;
        }
        return seen;
    }
    static string Names(int seen)
    {
        string s = "";
        foreach (var a in AIAgent.All) if ((seen & 1 << a.Index) != 0) s += (s != "" ? "," : "") + a.Name;
        return s;
    }
    static string Mark(Entity e) => e.Index + ":" + e.Version;

    static bool On<T>(EntityManager em, Entity e) where T : unmanaged, IComponentData, IEnableableComponent => em.HasComponent<T>(e) && em.IsComponentEnabled<T>(e);
    static bool FinishedDropping(EntityManager em, Entity e) => On<FinishedDroppingLootCD>(em, e);
    static bool ToDrop(EntityManager em, Entity e) => em.HasComponent<FinishedDroppingLootCD>(e) && !em.IsComponentEnabled<FinishedDroppingLootCD>(e);   // a thing that can drop nothing has no such mark
    static bool Holds(EntityManager em, Entity e)
    {
        if (!em.HasBuffer<ContainedObjectsBuffer>(e)) return false;
        var held = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        for (int i = 0; i < held.Length; i++) if (held[i].objectID != ObjectID.None) return true;
        return false;
    }

    // ------------------------------------------------------------------ where its things fall and what they can be (DropLootSystem)

    static void Read(World server, EntityManager em, Fall f)
    {
        var e = f.Dead;
        var bank = AIReadQuery<PugDatabase.DatabaseBankCD>.Of(server).GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
        var o = em.GetComponentData<ObjectDataCD>(e);
        var at = em.GetComponentData<LocalTransform>(e).Position;
        f.Pos = at;
        bool grave = f.Of != null && f.Of.Grave != Entity.Null, boss = em.HasComponent<BossCD>(e), tile = em.HasComponent<TileCD>(e), plant = em.HasComponent<PlantCD>(e);
        bool loot = !On<DontDropLootCD>(em, e), self = !On<DontDropSelfCD>(em, e);

        // the squares: round the middle of the body; a boss's chest and table loot there and the rest round its own position, both
        // moved, or one place it names; a plant's harvest and a tile round their own position
        float half = AILootMatch.HalfOf(PugDatabase.GetEntitySize(o.objectID, bank, o.variation).x);
        var middle = at + PugDatabase.GetEntityLocalCenter(o.objectID, bank, o.variation, 0f);
        var other = middle;
        f.Chest = ObjectID.None;
        if (boss)
        {
            var b = em.GetComponentData<BossCD>(e);
            middle += b.chestSpawnOffset; other = at + b.chestSpawnOffset;
            if (math.lengthsq(b.chestSpawnPositionOverride) > 0.1f) middle = other = b.chestSpawnPositionOverride;
            if (loot) { f.Chest = (b.spawnOptionalChest ? b.optionalChestVersion : b.chestToSpawn).objectID; f.ChestTile = AIBody.TileOf(middle); }
        }
        else if (plant || tile) other = at;
        else if (em.HasComponent<DirectionCD>(e)) other = at + PugDatabase.GetEntityLocalCenter(o.objectID, bank, o.variation, em.GetComponentData<DirectionCD>(e).direction.x);
        f.Loot.Boxes = new[] { new AILootMatch.Box { X = middle.x, Z = middle.z, Half = half }, new AILootMatch.Box { X = other.x, Z = other.z, Half = half } };

        f.Loot.One = grave || boss;
        f.Loot.Kind = f.Of == null ? "other:" + o.objectID : grave ? "grave" : f.Of.From.K + ":" + f.Of.From.Name;
        var kind = grave ? null : tile ? OfTile(server, em, bank, em.GetComponentData<TileCD>(e), AIBody.TileOf(at), loot, self) : OfKind(server, em, bank, e, o, loot, self, plant);
        if (loot && Holds(em, e))
        {
            var all = kind == null ? new HashSet<(int id, int variation)>() : new HashSet<(int id, int variation)>(kind);
            var held = em.GetBuffer<ContainedObjectsBuffer>(e, true);
            for (int i = 0; i < held.Length; i++) if (held[i].objectID != ObjectID.None) all.Add(((int)held[i].objectID, held[i].variation));
            kind = all;
        }
        f.Loot.Items = kind ?? new HashSet<(int id, int variation)>();
    }

    // What an object of this kind can drop besides what it holds: every row of its loot table (whatever the biome), its loot list, its
    // seasonal loot when that is on, itself, a plant's harvest, a boss's chest.
    static HashSet<(int id, int variation)> OfKind(World server, EntityManager em, BlobAssetReference<PugDatabase.PugDatabaseBank> bank, Entity e, ObjectDataCD o, bool loot, bool self, bool plant)
    {
        int table = loot && em.HasComponent<DropsLootFromLootTableCD>(e) ? (int)em.GetComponentData<DropsLootFromLootTableCD>(e).lootTableID : 0;
        bool season = loot && em.HasComponent<SeasonalLootCD>(e) && em.GetComponentData<SeasonalLootCD>(e).requirementToDropFulfilled;
        self &= !plant && (em.HasComponent<MineableCD>(e) || em.HasComponent<DiggableCD>(e));
        var chest = loot && em.HasComponent<BossCD>(e) ? em.GetComponentData<BossCD>(e) : default;
        var key = ((int)o.objectID, o.variation, table, (loot ? 1 : 0) | (season ? 2 : 0) | (self ? 4 : 0) | (chest.spawnOptionalChest ? 8 : 0));
        if (Drops.TryGetValue(key, out var l)) return l;
        l = new HashSet<(int id, int variation)>();
        if (table != 0) l.UnionWith(OfTable(server, table));
        if (loot && em.HasBuffer<DropsLootBuffer>(e))
        {
            var list = em.GetBuffer<DropsLootBuffer>(e, true);
            for (int i = 0; i < list.Length; i++) l.Add(((int)list[i].lootDropID, 0));
        }
        if (season)
        {
            var blob = em.GetComponentData<SeasonalLootCD>(e).lootBlob;
            ref var list = ref blob.Value;
            for (int i = 0; i < list.Length; i++) l.Add(((int)list[i].lootDropID, 0));
        }
        if (self) l.Add(((int)o.objectID, em.HasComponent<AlwaysDropSpecificVariationCD>(e) ? em.GetComponentData<AlwaysDropSpecificVariationCD>(e).variation : o.variation));
        if (plant) l.Add(((int)em.GetComponentData<PlantCD>(e).objectToDropWhenHarvested, 0));
        l.Add(((int)(chest.spawnOptionalChest ? chest.optionalChestVersion : chest.chestToSpawn).objectID, 0));
        l.Remove((0, 0));
        return Drops[key] = l;
    }

    static HashSet<(int id, int variation)> OfTable(World server, int table)
    {
        if (Tables.TryGetValue(table, out var l)) return l;
        l = new HashSet<(int id, int variation)>();
        var bank = AIReadQuery<LootTableBankCD>.Of(server).GetSingleton<LootTableBankCD>().Value;
        ref var tables = ref bank.Value.lootTables;
        for (int i = 0; i < tables.Length; i++)
        {
            ref var t = ref tables[i];
            if ((int)t.lootTableID != table) continue;
            for (int k = 0; k < t.lootTable.Length; k++) l.Add(((int)t.lootTable[k].objectID, 0));
            for (int k = 0; k < t.guaranteedDropsLootTable.Length; k++) l.Add(((int)t.guaranteedDropsLootTable[k].objectID, 0));
        }
        l.Remove((0, 0));
        return Tables[table] = l;
    }

    // What breaking a tile gives there: itself, the ore in it, what stands on it and goes with it, and a wall's finds.
    static HashSet<(int id, int variation)> OfTile(World server, EntityManager em, BlobAssetReference<PugDatabase.PugDatabaseBank> bank, TileCD tile, int2 at, bool loot, bool self)
    {
        var l = new HashSet<(int id, int variation)>();
        var needed = new NativeList<TileType>(4, Allocator.Temp);
        foreach (var layer in new AITileReader(server).Layers(at))
        {
            needed.Clear();
            layer.tileType.GetNeededTile(ref needed);
            bool goes = false; for (int i = 0; i < needed.Length; i++) goes |= needed[i] == tile.tileType;
            bool own = layer.tileset == tile.tileset && layer.tileType == tile.tileType;
            if (!layer.tileType.IsContainedResource() && !(loot && (own && self || goes))) continue;
            var item = ItemOf(em, bank, layer.tileset, layer.tileType == TileType.ground ? TileType.wall : layer.tileType);
            if (item.id == 0) continue;
            l.Add(item);
            if (layer.tileType == TileType.wall) l.UnionWith(OfTable(server, (int)LootTableID.ArcheologistWallLoot));
        }
        needed.Dispose();
        return l;
    }
    static (int id, int variation) ItemOf(EntityManager em, BlobAssetReference<PugDatabase.PugDatabaseBank> bank, int tileset, TileType type)
    {
        if (TileItems.TryGetValue((tileset, type), out var item)) return item;
        var o = PugDatabase.GetObjectData(tileset, type, bank);
        if (o.objectID != ObjectID.None && PugDatabase.GetEntityObjectInfo(o.objectID, bank, o.variation).objectType != ObjectType.NonObtainable)
        {
            var prefab = PugDatabase.GetPrimaryPrefabEntity(o.objectID, bank, o.variation);
            item = ((int)o.objectID, prefab != Entity.Null && em.HasComponent<AlwaysDropSpecificVariationCD>(prefab) ? em.GetComponentData<AlwaysDropSpecificVariationCD>(prefab).variation : o.variation);
        }
        return TileItems[(tileset, type)] = item;
    }

    // ------------------------------------------------------------------ the chest a boss leaves

    // the holders of its chest's kind on the tile the game puts that on
    static void ChestsAt(EntityManager em, EntityQuery holders, Fall f, List<Entity> into)
    {
        using (var ents = holders.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
                if (em.GetComponentData<ObjectDataCD>(e).objectID == f.Chest && AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position).Equals(f.ChestTile)) into.Add(e);
    }

    // The chest, read as it appears: the one that was not there before the drop. Where one stood the game puts none (the things fall on
    // the ground, the chest as an item among them). Something else that dropped onto the same tile meanwhile has its things in it too: then
    // it is not kept as the boss's.
    static void FindChest(World server, EntityManager em, EntityQuery holders, Fall f)
    {
        if (f.Of == null) { f.Chest = ObjectID.None; return; }
        foreach (var x in WeighedOf)
            if (x != f && Array.Exists(x.Loot.Boxes, b => AIBody.TileOf(new float3(b.X, 0f, b.Z)).Equals(f.ChestTile)))
            {
                f.Chest = ObjectID.None;
                f.Note = $"its chest at ({f.ChestTile.x},{f.ChestTile.y}) is not told: {x.Loot.Kind} dropped onto the same tile";
                return;
            }
        var now = new List<Entity>();
        ChestsAt(em, holders, f, now);
        if (AILootMatch.Appeared(f.Stood, now, out var chest))
        {
            int kinds = AIBagLedger.BossChest(server, chest, new Origin
            {
                Seen = f.Of.Seen,
                From = new AIItemSource { K = AIItemSource.Boss, Name = f.Of.From.Name, Via = AIItemSource.Chest, Foe = f.Of.From.Foe, Tile = new[] { f.ChestTile.x, f.ChestTile.y } },
            });
            f.Note = $"its chest {f.Chest} {Mark(chest)} at ({f.ChestTile.x},{f.ChestTile.y}) holds {kinds} kind(s) of things, {_round - f.Dropped} tick(s) after the drop was seen";
            f.Chest = ObjectID.None;
            return;
        }
        if (_round - f.Dropped >= DropTicks - 1) f.Note = $"no new {f.Chest} seen at ({f.ChestTile.x},{f.ChestTile.y}), {f.Stood.Count} stood there before";
    }
}
