// AIFacilityBook — the game side of the base facility ledger (rules: Core/AIFacilityLedger.cs; the file: AIPlacedObjectBook). Reads the
// world only, never writes to it.
//   Begin · Rows · Add · Look   one base stock read (AIBaseStockReader.Read, at most every 2 s): the ledger's rows of each base, what the
//                               read found standing, then the rules with the bags of the host and the joined members · Bags
//   Placed                      PlaceSkill's confirm (AIPlacedObjectBook.Note): the other facility of that tile judged, a line closed
//   Follow                      the events: one log line each, the chest's roles to its new tile (AIShare.ChestMoved), the design slot of
//                               the tile it left (AIBasePlan.FacilitySlot), the one of the tile a person put it on (AIBasePlanPlace.Stands)
//   ChestRules                  which chests the ledger has standing / still has (AIChestRoles.Sync)
//   ReportLines · HasLine       the report's state.world.base_gone; whether an item has a line
//   Blocked                     the fact of a gone facility a blocked step needs (AIPlanner.Facility.cs)
//   Claim · Answer              a plan taken with its place steps; the answer's "gone"
//   DropsFor · Alive            the drops a place goal picks up first (AIPlaceGoal), as the last look read them; one of them read again
//   Placed · ChestBack          a chest put back: its contents on the ground, handed to the place goal to pick up; what is said of them after
// The ground is read at most once a look, and only while there are lines or a look asks of an empty row; what the others ask of it is that read.
// Nothing is looked at while the ledger, the world's bases, the main base's range or the game database is not read: everything stays as
// without the looks. Player.log lines start with FACILITY.
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIFacilityBook
{
    static readonly AIFacilityLedger Rules = new AIFacilityLedger();
    static readonly Dictionary<ObjectID, FacilityKind> Kinds = new Dictionary<ObjectID, FacilityKind>();
    static readonly Dictionary<string, ObjectID> Ids = new Dictionary<string, ObjectID>(StringComparer.Ordinal);
    static Dictionary<string, HashSet<string>> _includes;   // facility → the lower ones whose work it does (null: not read yet)
    static readonly List<FacilityDrop> Drops = new List<FacilityDrop>();   // the drops round the lines' tiles, as the last look read them
    static readonly HashSet<Entity> PutBack = new HashSet<Entity>();   // the drops handed out as the contents of a chest put back: no other chest's
    static readonly Dictionary<(int x, int y), long> RecentlyClosedSpills = new Dictionary<(int x, int y), long>();
    const long RecentClosedSpillTtlMs = 120_000;
    sealed class Drop : FacilityDrop { public Entity E; }

    // the world's bases and the main base's range are read: which base a tile is of can be told
    static bool BasesKnown => AIBase.BasesLoaded(AIPlayerSpikeMod.WorldId) && (!AIBaseArea.On || AIBaseArea.Loaded);
    static AIPlacedObjects Ledger() => AIPlacedObjectBook.Ledger(AIPlayerSpikeMod.WorldId);
    internal static Entity EntityOf(FacilityDrop d) => d is Drop own ? own.E : Entity.Null;
    internal static bool PeekBasesKnown() => BasesKnown;
    internal static AIPlacedObjects PeekLedger() => Ledger();
    /// <summary>The world left: what the looks remembered goes (the ledger is the file's).</summary>
    public static void Clear() { Rules.Clear(); Drops.Clear(); PutBack.Clear(); RecentlyClosedSpills.Clear(); }

    static void NoteRecentlyClosedSpill(int x, int y, long nowMs)
    {
        var expired = new List<(int x, int y)>();
        foreach (var kv in RecentlyClosedSpills)
            if (nowMs < kv.Value || nowMs - kv.Value > RecentClosedSpillTtlMs) expired.Add(kv.Key);
        foreach (var k in expired) RecentlyClosedSpills.Remove(k);
        RecentlyClosedSpills[(x, y)] = nowMs;
    }

    internal static bool WasRecentlyClearedSpill(int x, int y, long nowMs)
        => RecentlyClosedSpills.TryGetValue((x, y), out long at) && nowMs >= at && nowMs - at <= RecentClosedSpillTtlMs;

    internal static List<(int x, int y)> SpillTiles()
    {
        var l = new List<(int x, int y)>();
        var book = Ledger();
        if (book == null) return l;
        foreach (var s in book.Spills) l.Add((s.X, s.Y));
        return l;
    }

    internal static bool HasOpenSpill() { var book = Ledger(); return book != null && book.Spills.Count > 0; }
    internal static FacilitySpill MatchSpill(int x, int y) { var book = Ledger(); return book?.Spills.Find(s => s.X == x && s.Y == y); }

    internal static List<FacilitySpill> OverlappingSpills(int x, int y, string member)
    {
        var list = new List<FacilitySpill>();
        var book = Ledger();
        if (book == null) return list;
        FacilitySpill exact = null;
        int span = AIFacilityLines.GroundTiles * 2;
        foreach (var s in book.Spills)
        {
            if (Math.Abs(s.X - x) > span || Math.Abs(s.Y - y) > span) continue;
            if (s.ClaimBy != "" && s.ClaimBy != member) continue;
            if (s.X == x && s.Y == y) exact = s;
            else list.Add(s);
        }
        if (exact != null) list.Insert(0, exact);
        return list;
    }

    internal static bool IsSpillSureForPlayer(World server, Entity player, int x, int y)
    {
        if (server == null) return false;
        if (AIBaseStockReader.SpillAreaSureNow(server)(x, y)) return true;
        if (player == Entity.Null || !server.EntityManager.Exists(player)) return false;
        int2 me = AIBody.TileOf(AIBody.Pos(server, player));
        return math.max(math.abs(me.x - x), math.abs(me.y - y)) <= AIFacilityLines.GroundTiles
            && AIBaseStockReader.SpillAreaLiveNow(server)(x, y);
    }

    internal static bool IsExcludedGroundDrop(World server, FacilityDrop d)
    {
        if (!Alive(server, d, out float3 at)) return true;
        if (AIBasePlan.MoveDropAt(AIBody.TileOf(at), IdOf(d.Item))) return true;
        if (d is Drop own && AIDeathWatch.Told(server, own.E, out var org) && org != null
            && (org.Grave != Entity.Null || org.From?.K == "grave"))
            return true;
        return false;
    }

    internal static bool CanCarryDrop(World server, Entity player, FacilityDrop d, out float3 at)
    {
        if (!Alive(server, d, out at, out var sample)) return false;
        return AIInventory.CarriedHasRoomFor(server, player, sample);
    }

    // ------------------------------------------------------------------ the game data

    // a base facility: a chest, or a station the base stock read takes in. None: not one, or not told yet
    internal static FacilityKind KindOf(World server, ObjectID id)
    {
        if (id == ObjectID.None) return FacilityKind.None;
        if (Kinds.TryGetValue(id, out var kind)) return kind;
        if (!AICook.IsDbReady(server)) return FacilityKind.None;
        var cls = AIBaseStockReader.TryClassifyStation(server, id, out _, out _);
        kind = AIBase.IsChestItem(server, id) ? FacilityKind.Chest : cls == AIBaseStockReader.StationClass.Accept ? FacilityKind.Station : FacilityKind.None;
        if (cls != AIBaseStockReader.StationClass.Defer) Kinds[id] = kind;
        return kind;
    }
    internal static ObjectID IdOf(string item)
    {
        if (!Ids.TryGetValue(item, out var id)) Ids[item] = id = Enum.TryParse(item, out ObjectID v) ? v : ObjectID.None;
        return id;
    }

    // every prefab's list of the crafting facilities it does the work of, the facility itself left out; read once
    static Dictionary<string, HashSet<string>> Includes(World server)
    {
        if (_includes != null || !AICook.IsDbReady(server)) return _includes;
        var em = server.EntityManager;
        var all = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
            {
                if (id == ObjectID.None) continue;
                var p = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                if (p == Entity.Null || !em.Exists(p) || !em.HasBuffer<IncludedCraftingBuildingsBuffer>(p)) continue;
                var b = em.GetBuffer<IncludedCraftingBuildingsBuffer>(p, true);
                var low = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID != id && b[i].objectID != ObjectID.None) low.Add(b[i].objectID.ToString());
                if (low.Count > 0) all[id.ToString()] = low;
            }
        }
        AIPlayerSpikeMod.Log($"FACILITY lists read: {all.Count} facilities do the work of lower ones");
        return _includes = all;
    }

    // ------------------------------------------------------------------ the facts

    // null: something the rules need is not read yet
    static FacilityFacts Facts(World server, AIPlacedObjects book, long nowMs)
    {
        if (server == null || book == null || !BasesKnown) return null;
        var includes = Includes(server);
        if (includes == null) return null;
        var f = new FacilityFacts
        {
            Book = book, NowMs = nowMs, Unix = nowMs / 1000, Includes = includes, Items = AIFacilityLedger.ItemsOf(book),
            BaseOf = AIBaseStockReader.BaseOf, KindOf = item => KindOf(server, IdOf(item)),
            SpillSure = AIBaseStockReader.SpillAreaSureNow(server),
            ExcludeDrop = d => IsExcludedGroundDrop(server, d),
            Dead = AIFacilityDeath.Lately(), LastItems = LastItems, ReadGround = tiles => ReadGround(server, tiles),
        };
        foreach (var b in AIShare.SharedBases()) f.Points[b.Id] = (b.X, b.Y);
        return f;
    }
    static void Bags(World server, FacilityFacts f) => Bags(server, f.Items, out f.Host, f.Members);
    /// <summary>The counts of items in the host's bag (null: not there) and in each joined member's.</summary>
    internal static void Bags(World server, HashSet<string> items, out Dictionary<string, int> host, Dictionary<string, Dictionary<string, int>> members)
    {
        var h = AIBody.HostEntity(server);
        host = h == Entity.Null ? null : Bag(server, h, items);
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (server.EntityManager.Exists(p)) members[a.Name] = Bag(server, p, items);
        }
    }
    static Dictionary<string, int> Bag(World server, Entity player, HashSet<string> items)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        var bag = AIBody.InventoryCounts(server, player);
        foreach (var item in items) if (bag.TryGetValue(IdOf(item), out int n) && n > 0) d[item] = n;
        return d;
    }
    // what the board's row of the chest last read says (null: no row, or never opened)
    static Dictionary<string, int> LastItems(int x, int y, string item) =>
        AIShare.Board.Chests.TryGetValue(AIPlaces.ObjectId("chest", item, x, y), out var c) && c.Opened ? new Dictionary<string, int>(c.Items, StringComparer.Ordinal) : null;
    // every drop round these tiles, the ones the game disabled far from every player too
    static List<FacilityDrop> ReadGround(World server, List<(int x, int y)> tiles)
    {
        var l = new List<FacilityDrop>();
        if (tiles.Count == 0) return l;
        var em = server.EntityManager;
        var desc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (AIFrameProf.S("facility.ground"))
        using (var q = em.CreateEntityQuery(desc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                float3 at = em.GetComponentData<LocalTransform>(e).Position;
                if (!tiles.Exists(t => math.abs(at.x - t.x) <= AIFacilityLines.GroundTiles && math.abs(at.z - t.y) <= AIFacilityLines.GroundTiles)) continue;
                if (em.GetComponentData<PickUpItemCD>(e).state == PickUpItemState.HasBeenPickedUp) continue;
                foreach (var kv in AIBody.InventoryCounts(server, e))
                    if (kv.Value > 0) l.Add(new Drop { E = e, X = at.x, Y = at.z, Item = kv.Key.ToString(), Count = kv.Value });
            }
        return l;
    }
    // every facility standing in the world now, by tile
    static HashSet<(int x, int y, string item)> StandingNow(World server)
    {
        var here = new HashSet<(int x, int y, string item)>();
        var em = server.EntityManager;
        var all = AIBaseStockReader.ChestEntities(server);
        all.AddRange(AIBaseStockReader.StationEntities(server));
        foreach (var e in all)
        {
            if (!em.HasComponent<ObjectDataCD>(e) || em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
            int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            here.Add((t.x, t.y, em.GetComponentData<ObjectDataCD>(e).objectID.ToString()));
        }
        return here;
    }

    // ------------------------------------------------------------------ a base stock read

    /// <summary>The facts of a read before its bases are applied. Null: no look with this read.</summary>
    internal static FacilityFacts Begin(World server, long nowMs)
    {
        try { return Facts(server, Ledger(), nowMs); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: look not begun", e); return null; }
    }
    /// <summary>How many of the ledger's facilities of kind stand in the base (0 with no look).</summary>
    internal static int Rows(FacilityFacts f, string baseId, FacilityKind kind) => f == null ? 0 : AIFacilityLedger.Count(f, baseId, kind);
    /// <summary>One base's read: what stands in it, and whether its chests and its stations were read.</summary>
    internal static void Add(World server, FacilityFacts f, string baseId, List<BoardChest> chests, List<BoardStation> stations, bool settled, bool chestsRead, bool stationsRead)
    {
        if (f == null) return;
        var b = new FacilityLookBase { Id = baseId, Settled = settled, ChestsRead = chestsRead, StationsRead = stationsRead };
        foreach (var c in chests) if (AIFacilityLedger.ParseKey(c.Key, out string item, out _, out _) && KindOf(server, IdOf(item)) == FacilityKind.Chest) b.Seen.Add((c.X, c.Y, item));
        foreach (var s in stations) if (KindOf(server, IdOf(s.Kind)) == FacilityKind.Station) b.Seen.Add((s.X, s.Y, s.Kind));
        f.Bases.Add(b);
    }
    /// <summary>The rules over the read's bases; the ledger saved and the events followed.</summary>
    internal static void Look(World server, FacilityFacts f, Func<int, int, bool> tileSure)
    {
        if (f == null) return;
        try
        {
            using (AIFrameProf.S("facility.look"))
            {
                f.TileSure = tileSure; f.PlanOf = AIPlanner.FacilityPlanOf;
                Bags(server, f);
                var ev = Rules.Look(f, out bool changed);
                if (changed) AIPlacedObjectBook.Changed(f.Book);
                Drops.Clear();
                if (f.Book.Gone.Count > 0 || f.Book.Spills.Count > 0) Drops.AddRange(f.Ground);
                Follow(ev);
                foreach (var (id, why) in Rules.Unlooked) AIPlayerSpikeMod.Log($"FACILITY base {id}{RangeWords(id)}: read for {AIFacilityLedger.UnlookedMs / 1000}s with no first look — {why}; its facilities are not kept track of until then");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: look failed", e); }
    }

    // " (x -128..106, y -128..83)", the range its first look needs loaded ("": judged by the distance to its point)
    static string RangeWords(string baseId)
    {
        foreach (var b in AIShare.SharedBases())
        {
            if (b.Id != baseId) continue;
            var r = AIBaseArea.ShareBox(b);
            return r.HasValue ? $" (x {r.Value.x0}..{r.Value.x1}, y {r.Value.y0}..{r.Value.y1})" : "";
        }
        return "";
    }

    // ------------------------------------------------------------------ a member's placing

    /// <summary>A member saw item placed at (x, y); note puts its row into book (run once whatever happens here). Returns note's answer;
    /// events: for Follow, once the ledger is saved.</summary>
    internal static bool Placed(AIPlacedObjects book, int x, int y, ObjectID item, Func<bool> note, out List<FacilityEvent> events)
    {
        events = null;
        bool done = false, kept = false;
        bool Note() { if (!done) { done = true; kept = note(); } return kept; }
        try
        {
            var server = AIMemory.TryServerWorld();
            var f = Facts(server, book, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (f != null)
            {
                f.TileSure = AIBaseStockReader.TileMissNow(server);
                f.PlaceSrc = AIGoals.Goal?.source ?? "";
                Bags(server, f);
                HashSet<(int x, int y, string item)> here = null;
                string me = AIAgent.Cur?.Name ?? "";
                events = Rules.Placed(f, x, y, item.ToString(), me, AIPlaceGoal.Picked(server, item), AIBasePlan.PlacedByMove(new int2(x, y), item), () => here ?? (here = StandingNow(server)), Note);
                var back = events.Find(e => e.ByMember && e.Chest && e.Items != null);
                if (back != null)
                {
                    PutBack.RemoveWhere(d => !server.EntityManager.Exists(d));
                    var its = AIFacilityLines.AttributedGroundForCandidate(book, f.Ground, back.X, back.Y, back.Items, d => (d is Drop o && PutBack.Contains(o.E)) || IsExcludedGroundDrop(server, d));
                    foreach (var d in its) PutBack.Add(((Drop)d).E);
                    AIPlaceGoal.NoteChestBack(item, back, its);
                }
                else
                {
                    var spillEv = events.Find(e => e.Kind == FacilityChange.SpillOpened && e.X == x && e.Y == y);
                    if (spillEv != null)
                    {
                        var sp = book.Spills.Find(s => s.N == spillEv.N);
                        if (sp != null && sp.Items != null && sp.Items.Count > 0)
                        {
                            PutBack.RemoveWhere(d => !server.EntityManager.Exists(d));
                            var its = AIFacilityLines.AttributedGroundForCandidate(book, f.Ground, sp.X, sp.Y, sp.Items, d => (d is Drop o && PutBack.Contains(o.E)) || IsExcludedGroundDrop(server, d));
                            foreach (var d in its) PutBack.Add(((Drop)d).E);
                            var synth = new FacilityEvent
                            {
                                Kind = FacilityChange.Stands,
                                N = sp.N,
                                Item = sp.Item,
                                Base = spillEv.Base,
                                X = sp.X,
                                Y = sp.Y,
                                ToX = sp.X,
                                ToY = sp.Y,
                                Chest = true,
                                ByMember = true,
                                Items = sp.Items,
                            };
                            AIPlaceGoal.NoteChestBack(item, synth, its);
                        }
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: placing not matched with the ledger's lines", e); }
        return Note();
    }
    /// <summary>What is said of the chests the current member put back (AIFacilityLines.ChestBack), by the ground and its bag now ("": nothing).</summary>
    internal static string ChestBack(World server, List<FacilityEvent> chests)
    {
        string words = "";
        try
        {
            var book = Ledger();
            var ground = ReadGround(server, chests.ConvertAll(e => (e.X, e.Y)));
            foreach (var e in chests)
            {
                if (e.Items == null || e.Items.Count == 0) continue;
                var mineGround = book != null
                    ? AIFacilityLines.AttributedGroundForCandidate(book, ground, e.X, e.Y, e.Items, d => IsExcludedGroundDrop(server, d))
                    : ground.FindAll(d => !IsExcludedGroundDrop(server, d));
                string t = AIFacilityLines.ChestBack(e, mineGround, Bag(server, AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur), new HashSet<string>(e.Items.Keys, StringComparer.Ordinal)));
                if (t != "") words += " · " + t;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: the chest's contents not told", e); }
        return words;
    }

    // ------------------------------------------------------------------ what follows a change

    internal static void Follow(List<FacilityEvent> events)
    {
        if (events == null) return;
        var book = Ledger();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var e in events)
        {
            AIPlayerSpikeMod.Log("FACILITY " + e.Text);
            if (e.Kind == FacilityChange.SpillOpened) RecentlyClosedSpills.Remove((e.X, e.Y));
            else if (e.Kind == FacilityChange.SpillCleared) NoteRecentlyClosedSpill(e.X, e.Y, nowMs);
            else if (e.Kind == FacilityChange.Moved && e.Chest) AIShare.ChestMoved(e.Base, AIPlaces.ObjectId("chest", e.Item, e.X, e.Y), AIPlaces.ObjectId("chest", e.Item, e.ToX, e.ToY));
        }
        foreach (var e in events)
        {
            var act = AIFacilityLedger.OldSlot(book, e, out string there);   // the slot of the tile it left
            if (act == FacilitySlotAct.None) continue;
            try { if (act == FacilitySlotAct.Stands) AIBasePlanPlace.Stands(IdOf(there), e.X, e.Y); else AIBasePlan.FacilitySlot(e.Item, e.X, e.Y, act == FacilitySlotAct.Keep); }
            catch (Exception ex) { AIPlayerSpikeMod.LogError("facility: design slot not let go or kept", ex); }
        }
        // the slots of the tiles they stand on now (a member's own placing marks its slot itself)
        foreach (var e in events)
        {
            if (e.ByMember || e.Kind != FacilityChange.Moved && e.Kind != FacilityChange.Stands) continue;
            try { AIBasePlanPlace.Stands(IdOf(e.Item), e.ToX, e.ToY); }
            catch (Exception ex) { AIPlayerSpikeMod.LogError("facility: design slot not marked placed", ex); }
        }
    }

    // ------------------------------------------------------------------ the lines told, claimed and answered

    // the facts of now for the words of the lines; the ground: the last look's
    static FacilityFacts Told(World server, AIPlacedObjects book)
    {
        var f = Facts(server, book, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (f == null) return null;
        Bags(server, f);
        f.TileSure = AIBaseStockReader.TileMissNow(server);
        f.Ground = Drops.FindAll(d => Alive(server, d, out _));   // the bags are of now: one picked up since the look is in a bag alone
        f.BaseLabel = id => id != null && f.Points.TryGetValue(id, out var p) && id != AIWorldBaseSet.MainId ? $"전초기지(tile:{p.x},{p.y})" : "본 기지";
        f.InChests = (id, item) =>
        {
            var l = new List<(int x, int y, int n)>();
            foreach (var c in AIShare.Board.Chests.Values)
                if (c.Items.TryGetValue(item, out int n) && n > 0 && f.BaseAt(c.X, c.Y) == id) l.Add((c.X, c.Y, n));
            l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            return l;
        };
        Func<int, int, bool> loaded = null;
        Dictionary<int2, (Entity e, ObjectID id)> placed = null;   // what stands on the lines' tiles, read once for all of them
        Dictionary<int2, (Entity e, ObjectID id)> OnLines()
        {
            if (placed != null) return placed;
            var tiles = new HashSet<int2>();
            foreach (var g in book.Gone) tiles.Add(new int2(g.X, g.Y));
            return placed = AIEdge.PlacedOn(server, tiles);
        }
        f.TileWord = (x, y) => (loaded ?? (loaded = AIBaseStockReader.SureTiles(server)))(x, y) ? TileWord(server, new int2(x, y), OnLines()) : null;
        return f;
    }
    static string TileWord(World server, int2 t, Dictionary<int2, (Entity e, ObjectID id)> placed)
    {
        if (placed.TryGetValue(t, out var on)) return $"{on.id}{StationIntentRules.I(on.id.ToString())} 있음";
        var tr = new AITileReader(server);
        if (!tr.Ok) return null;
        return tr.HasWall(t, out _, out _, out _) ? "벽이 있음" : tr.Walkable(t) ? "" : $"{tr.Top(t).tileType} 칸";
    }

    /// <summary>The report's state.world.base_gone (null: no line, or the ledger is not read).</summary>
    internal static List<string> ReportLines(World server)
    {
        try
        {
            var book = Ledger();
            if (book == null || (book.Gone.Count == 0 && book.Spills.Count == 0)) return null;
            using (AIFrameProf.S("facility.report"))
            {
                var f = Told(server, book);
                return f == null ? null : AIFacilityLines.Lines(f);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: report lines failed (none)", e); return null; }
    }
    /// <summary>The lower facilities whose work this one does (none: no list, or not read yet).</summary>
    internal static List<string> LowerOf(string item) => _includes != null && _includes.TryGetValue(item, out var low) ? new List<string>(low) : new List<string>();
    /// <summary>How many of the lines that wait, of item in the base of tile at, the current member's plan has the placing of.</summary>
    internal static int PutsBack(ObjectID item, int2 at)
    {
        var book = Ledger(); string id = AIBaseStockReader.BaseOf(at.x, at.y), me = AIAgent.Cur?.Name ?? "", name = item.ToString();
        return book == null || id == null || me == "" ? 0 : book.Gone.FindAll(g => g.State == FacilityGone.Wait && g.ClaimBy == me && g.Item == name && AIBaseStockReader.BaseOf(g.X, g.Y) == id).Count;
    }
    /// <summary>Whether a chest of the base of tile at holds item, as the board has it.</summary>
    internal static bool InBaseChest(ObjectID item, int2 at)
    {
        string id = AIBaseStockReader.BaseOf(at.x, at.y), name = item.ToString();
        if (id != null) foreach (var c in AIShare.Board.Chests.Values) if (c.Items.TryGetValue(name, out int n) && n > 0 && AIBaseStockReader.BaseOf(c.X, c.Y) == id) return true;
        return false;
    }
    /// <summary>Whether a facility of item has a line.</summary>
    internal static bool HasLine(string item) { var book = Ledger(); return book != null && book.Gone.Exists(g => g.Item == item); }

    /// <summary>The fact of a gone facility the blocked step needs ("": none).</summary>
    internal static string Blocked(World server, FacilityNeed need)
    {
        var f = Told(server, Ledger());
        if (f == null) return "";
        HashSet<(int x, int y, string item)> here = null;
        return Rules.Blocked(f, need, () => here ?? (here = StandingNow(server)));
    }

    /// <summary>The current member's plan src was taken with these place and pickup steps left.</summary>
    internal static void Claim(string src, List<FacilityPlace> places, List<FacilityPickup> pickups = null)
    {
        var book = Ledger();
        if (book == null) return;
        string me = AIAgent.Cur?.Name ?? "";
        var ev = new List<FacilityEvent>();
        if (book.Gone.Count > 0 && places != null && places.Count > 0 && BasesKnown)
            ev.AddRange(AIFacilityLines.Claim(book, me, src, places, AIBaseStockReader.BaseOf));
        if (book.Spills.Count > 0 && pickups != null && pickups.Count > 0)
            ev.AddRange(AIFacilityLines.ClaimSpills(book, me, src, pickups, AIBaseStockReader.BaseOf));
        Saved(book, ev);
    }
    /// <summary>Re-claims open spills for member's resumed plan pickup steps.</summary>
    internal static void ClaimSpillsOnly(string src, List<FacilityPickup> pickups)
    {
        var book = Ledger();
        if (book == null || book.Spills.Count == 0 || pickups == null || pickups.Count == 0) return;
        Saved(book, AIFacilityLines.ClaimSpills(book, AIAgent.Cur?.Name ?? "", src, pickups, AIBaseStockReader.BaseOf));
    }
    /// <summary>Immediately releases spill claims owned by member outside member's active plan.</summary>
    internal static void ReleaseSpillsFor(string member, FacilityPlan plan)
    {
        var book = Ledger();
        if (book == null || book.Spills.Count == 0 || string.IsNullOrEmpty(member)) return;
        var ev = new List<FacilityEvent>();
        AIFacilityLedger.ReleaseSpillsFor(book, member, plan, AIBaseStockReader.BaseOf, ev);
        Saved(book, ev);
    }
    /// <summary>The current member's answer forgets line n; places/pickups: the steps of its plan from now on. Null: done, else why nothing changed.</summary>
    internal static string Answer(int n, List<FacilityPlace> places, List<FacilityPickup> pickups = null)
    {
        var book = Ledger();
        if (book == null) return $"gone {AIFacilityLines.Key(n)}: 시설 대장을 지금 읽을 수 없음";
        string why = AIFacilityLines.Answer(book, n, AIAgent.Cur?.Name ?? "", places, pickups, AIBaseStockReader.BaseOf, out var forgot);
        if (forgot != null) Saved(book, new List<FacilityEvent> { forgot });
        return why;
    }

    /// <summary>Returns attributed ground drops physically within GroundTiles of (x, y) across unclaimed or member-claimed spills.</summary>
    internal static List<FacilityDrop> SpillDropsFor(World server, int x, int y, string member)
    {
        var book = Ledger();
        if (server == null || book == null || book.Spills.Count == 0) return new List<FacilityDrop>();
        var ground = ReadGround(server, new List<(int x, int y)> { (x, y) });
        return AIFacilityLines.SpillDropsInRange(book, ground, x, y, member, d => IsExcludedGroundDrop(server, d));
    }

    /// <summary>Returns live attributed ground drops for the given put-back chests, deduplicated by entity.</summary>
    internal static List<FacilityDrop> LiveContentsDrops(World server, List<FacilityEvent> chests)
    {
        var res = new List<FacilityDrop>();
        var book = Ledger();
        if (server == null || book == null || chests == null || chests.Count == 0) return res;
        var centers = new List<(int x, int y)>();
        foreach (var ce in chests) if (!centers.Contains((ce.X, ce.Y))) centers.Add((ce.X, ce.Y));
        var ground = ReadGround(server, centers);
        if (ground.Count == 0) return res;
        Dictionary<int, List<FacilityDrop>> attr = null;
        var seen = new HashSet<Entity>();
        foreach (var ce in chests)
        {
            var sp = book.Spills.Find(s => s.X == ce.X && s.Y == ce.Y);
            List<FacilityDrop> list;
            if (sp != null)
            {
                if (attr == null) attr = AIFacilityLines.AttributeSpillDrops(book, ground, d => IsExcludedGroundDrop(server, d));
                list = attr.TryGetValue(sp.N, out var mine) ? mine : null;
            }
            else
            {
                list = AIFacilityLines.ContentsOf(book, ground, ce, d => IsExcludedGroundDrop(server, d));
            }
            if (list == null) continue;
            foreach (var d in list)
            {
                var e = EntityOf(d);
                if (e != Entity.Null && !seen.Add(e)) continue;
                res.Add(d);
            }
        }
        return res;
    }

    /// <summary>Syncs spill lines after normal ContentsGoing end: closes confirmed-empty spills and keeps claims owned by remaining active pickup steps.</summary>
    internal static void SyncSpillsAfterContents(World server, List<FacilityEvent> chests)
        => SyncSpillsAfterContents(server, AIAgent.Cur != null ? AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur) : Entity.Null, chests);

    internal static void SyncSpillsAfterContents(World server, Entity player, List<FacilityEvent> chests)
    {
        try
        {
            var book = Ledger();
            if (server == null || book == null || book.Spills.Count == 0 || chests == null || chests.Count == 0) return;
            string me = AIAgent.Cur?.Name ?? "";
            var plan = !string.IsNullOrEmpty(me) ? AIPlanner.FacilityPlanOf(me) : null;
            string activeSrc = plan?.ActiveSource ?? "";
            var activePickups = plan?.ActivePickups;
            var centers = new List<(int x, int y)>();
            foreach (var ce in chests) if (!centers.Contains((ce.X, ce.Y))) centers.Add((ce.X, ce.Y));
            var ground = ReadGround(server, centers);
            var attr = AIFacilityLines.AttributeSpillDrops(book, ground, d => IsExcludedGroundDrop(server, d));
            var ev = new List<FacilityEvent>();
            foreach (var ce in chests)
            {
                var s = book.Spills.Find(sp => sp.X == ce.X && sp.Y == ce.Y);
                if (s == null) continue;
                bool sure = IsSpillSureForPlayer(server, player, s.X, s.Y);
                int left = attr.TryGetValue(s.N, out var mine) ? mine.Count : 0;
                if (sure && left == 0)
                {
                    book.CloseSpill(s);
                    ev.Add(new FacilityEvent
                    {
                        Kind = FacilityChange.SpillCleared,
                        N = s.N,
                        Item = s.Item,
                        Base = AIBaseStockReader.BaseOf(s.X, s.Y) ?? "",
                        X = s.X,
                        Y = s.Y,
                        ToX = s.X,
                        ToY = s.Y,
                        Chest = true,
                        Who = me,
                        Why = "contents picked up",
                    });
                }
                else if (activeSrc != "" && activePickups != null && activePickups.Exists(pk => pk.X == s.X && pk.Y == s.Y)
                    && (s.ClaimBy == "" || s.ClaimBy == me))
                {
                    if (s.ClaimBy != me || s.ClaimSrc != activeSrc || s.LastWhy != "")
                    {
                        s.ClaimBy = me;
                        s.ClaimSrc = activeSrc;
                        s.LastWhy = "";
                        ev.Add(new FacilityEvent
                        {
                            Kind = FacilityChange.SpillClaim,
                            N = s.N,
                            Item = s.Item,
                            Base = AIBaseStockReader.BaseOf(s.X, s.Y) ?? "",
                            X = s.X,
                            Y = s.Y,
                            ToX = s.X,
                            ToY = s.Y,
                            Chest = true,
                            Who = me,
                        });
                    }
                }
                else if (s.ClaimBy == me)
                {
                    s.ClaimBy = "";
                    s.ClaimSrc = "";
                    s.LastWhy = "";
                    ev.Add(new FacilityEvent
                    {
                        Kind = FacilityChange.SpillUnclaim,
                        N = s.N,
                        Item = s.Item,
                        Base = AIBaseStockReader.BaseOf(s.X, s.Y) ?? "",
                        X = s.X,
                        Y = s.Y,
                        ToX = s.X,
                        ToY = s.Y,
                        Chest = true,
                        Who = me,
                        Why = "",
                    });
                }
            }
            Saved(book, ev);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: spill sync after contents failed", e); }
    }

    /// <summary>Closes target spill and overlapping unclaimed/self-claimed spills whose areas are loaded and empty.</summary>
    internal static void CloseEmptySpills(World server, Entity player, int x, int y, string member, bool targetConfirmedEmpty = false)
    {
        try
        {
            var book = Ledger();
            if (server == null || book == null || book.Spills.Count == 0) return;
            var spills = OverlappingSpills(x, y, member);
            if (spills.Count == 0) return;
            var toClose = new List<FacilitySpill>();
            var others = new List<FacilitySpill>();
            foreach (var s in spills)
            {
                if (!IsSpillSureForPlayer(server, player, s.X, s.Y)) continue;
                if (targetConfirmedEmpty && s.X == x && s.Y == y) toClose.Add(s);
                else others.Add(s);
            }
            if (others.Count > 0)
            {
                var centers = others.ConvertAll(s => (s.X, s.Y));
                var ground = ReadGround(server, centers);
                var attr = AIFacilityLines.AttributeSpillDrops(book, ground, d => IsExcludedGroundDrop(server, d));
                foreach (var s in others)
                {
                    int left = attr.TryGetValue(s.N, out var mine) ? mine.Count : 0;
                    if (left == 0) toClose.Add(s);
                }
            }
            var ev = new List<FacilityEvent>();
            foreach (var s in toClose)
            {
                book.CloseSpill(s);
                ev.Add(new FacilityEvent
                {
                    Kind = FacilityChange.SpillCleared,
                    N = s.N,
                    Item = s.Item,
                    Base = AIBaseStockReader.BaseOf(s.X, s.Y) ?? "",
                    X = s.X,
                    Y = s.Y,
                    ToX = s.X,
                    ToY = s.Y,
                    Chest = true,
                    Who = member,
                    Why = "no drops left on ground",
                });
            }
            Saved(book, ev);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("facility: close empty spills failed", e); }
    }
    static void Saved(AIPlacedObjects book, List<FacilityEvent> events)
    {
        if (events.Count == 0) return;
        AIPlacedObjectBook.Changed(book);
        Follow(events);
    }

    // ------------------------------------------------------------------ the drops of the lines

    /// <summary>The drops the current member's place of item in the base picks up when its bag has none (AIFacilityLines.ForPlace), still
    /// there now, but one a base design move looks for (AIBasePlan.MoveDropAt).</summary>
    internal static List<(FacilityDrop drop, FacilityGone line)> DropsFor(World server, ObjectID item, string baseId)
    {
        if (Drops.Count == 0 || baseId == null) return new List<(FacilityDrop drop, FacilityGone line)>();
        var l = AIFacilityLines.ForPlace(Ledger(), Drops, item.ToString(), baseId, AIAgent.Cur?.Name ?? "", AIBaseStockReader.BaseOf);
        l.RemoveAll(o => !Alive(server, o.drop, out float3 at) || AIBasePlan.MoveDropAt(AIBody.TileOf(at), item));
        return l;
    }
    /// <summary>Whether that drop still lies there, and where (that one thing read again).</summary>
    internal static bool Alive(World server, FacilityDrop d, out float3 at) => Alive(server, d, out at, out _);

    internal static bool Alive(World server, FacilityDrop d, out float3 at, out ContainedObjectsBuffer sample)
    {
        at = default; sample = default;
        if (server == null || !(d is Drop own)) return false;
        var em = server.EntityManager; var e = own.E;
        if (!em.Exists(e) || !em.HasComponent<PickUpItemCD>(e) || !em.HasComponent<LocalTransform>(e)
            || !em.HasBuffer<ContainedObjectsBuffer>(e)
            || em.GetComponentData<PickUpItemCD>(e).state == PickUpItemState.HasBeenPickedUp) return false;
        var wantId = IdOf(d.Item);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        bool found = false;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i].objectID == wantId && AIInventory.Quantity(buf[i]) > 0) { sample = buf[i]; found = true; break; }
        }
        if (!found) return false;
        at = em.GetComponentData<LocalTransform>(e).Position;
        return true;
    }

    // ------------------------------------------------------------------ what the others ask

    /// <summary>The facilities the ledger has standing (none while it is not read).</summary>
    internal static IEnumerable<PlacedObject> Standing() => Ledger()?.Rows ?? new PlacedObject[0];

    /// <summary>Whether row o is left to the looks (AIFacilityLedger.Judges) — before the first one too.</summary>
    internal static bool Judges(PlacedObject o)
    {
        var server = AIMemory.TryServerWorld(); var id = IdOf(o.Item);
        if (server != null) KindOf(server, id);   // told and kept in Kinds, when it can be
        return AIFacilityLedger.Judges(BasesKnown, AIBaseStockReader.BaseOf(o.X, o.Y), Kinds.TryGetValue(id, out var kind) ? kind : (FacilityKind?)null);
    }

    /// <summary>For the chest roles, by the board's chest key: stands — the ledger has it standing (or it is no chest of the ledger's kind);
    /// kept — the ledger has it, standing or gone and not settled. Null while the looks do not run.</summary>
    internal static void ChestRules(World server, out Func<string, bool> stands, out Func<string, bool> kept)
    {
        stands = kept = null;
        var book = Ledger();
        if (book == null || _includes == null) return;
        bool Row(string item, int x, int y) => book.At(x, y)?.Item == item;
        stands = key => !AIFacilityLedger.ParseKey(key, out string item, out int x, out int y) || Row(item, x, y) || KindOf(server, IdOf(item)) != FacilityKind.Chest;
        kept = key => AIFacilityLedger.ParseKey(key, out string item, out int x, out int y) && (Row(item, x, y) || book.Gone.Exists(g => g.X == x && g.Y == y && g.Item == item));
    }
}
