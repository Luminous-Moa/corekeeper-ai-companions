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
    sealed class Drop : FacilityDrop { public Entity E; }

    // the world's bases and the main base's range are read: which base a tile is of can be told
    static bool BasesKnown => AIBase.BasesLoaded(AIPlayerSpikeMod.WorldId) && (!AIBaseArea.On || AIBaseArea.Loaded);
    static AIPlacedObjects Ledger() => AIPlacedObjectBook.Ledger(AIPlayerSpikeMod.WorldId);
    /// <summary>The world left: what the looks remembered goes (the ledger is the file's).</summary>
    public static void Clear() { Rules.Clear(); Drops.Clear(); PutBack.Clear(); }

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
                if (f.Book.Gone.Count > 0) Drops.AddRange(f.Ground);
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
                Bags(server, f);
                HashSet<(int x, int y, string item)> here = null;
                string me = AIAgent.Cur?.Name ?? "";
                events = Rules.Placed(f, x, y, item.ToString(), me, AIPlaceGoal.Picked(server, item), AIBasePlan.PlacedByMove(new int2(x, y), item), () => here ?? (here = StandingNow(server)), Note);
                var back = events.Find(e => e.ByMember && e.Chest && e.Items != null);
                if (back != null)
                {
                    PutBack.RemoveWhere(d => !server.EntityManager.Exists(d));
                    var its = AIFacilityLines.ContentsOf(book, f.Ground, back, d => d is Drop o && PutBack.Contains(o.E));
                    its.RemoveAll(d => !Alive(server, d, out float3 at) || AIBasePlan.MoveDropAt(AIBody.TileOf(at), IdOf(d.Item)));
                    foreach (var d in its) PutBack.Add(((Drop)d).E);
                    AIPlaceGoal.NoteChestBack(item, back, its);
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
            var ground = ReadGround(server, chests.ConvertAll(e => (e.X, e.Y)));
            foreach (var e in chests)
            {
                string t = AIFacilityLines.ChestBack(e, ground, Bag(server, AIPlayerSpikeMod.ServerPlayerOf(AIAgent.Cur), new HashSet<string>(e.Items.Keys, StringComparer.Ordinal)));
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
        foreach (var e in events)
        {
            AIPlayerSpikeMod.Log("FACILITY " + e.Text);
            if (e.Kind == FacilityChange.Moved && e.Chest) AIShare.ChestMoved(e.Base, AIPlaces.ObjectId("chest", e.Item, e.X, e.Y), AIPlaces.ObjectId("chest", e.Item, e.ToX, e.ToY));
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
            if (book == null || book.Gone.Count == 0) return null;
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

    /// <summary>The current member's plan src was taken with these place steps left.</summary>
    internal static void Claim(string src, List<FacilityPlace> places)
    {
        var book = Ledger();
        if (book == null || book.Gone.Count == 0 || places.Count == 0 || !BasesKnown) return;
        Saved(book, AIFacilityLines.Claim(book, AIAgent.Cur?.Name ?? "", src, places, AIBaseStockReader.BaseOf));
    }
    /// <summary>The current member's answer forgets line n; places: the place steps of its plan from now on. Null: done, else why nothing changed.</summary>
    internal static string Answer(int n, List<FacilityPlace> places)
    {
        var book = Ledger();
        if (book == null) return $"gone {AIFacilityLines.Key(n)}: 시설 대장을 지금 읽을 수 없음";
        string why = AIFacilityLines.Answer(book, n, AIAgent.Cur?.Name ?? "", places, AIBaseStockReader.BaseOf, out var forgot);
        if (forgot != null) Saved(book, new List<FacilityEvent> { forgot });
        return why;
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
    internal static bool Alive(World server, FacilityDrop d, out float3 at)
    {
        at = default;
        if (server == null || !(d is Drop own)) return false;
        var em = server.EntityManager; var e = own.E;
        if (!em.Exists(e) || !em.HasComponent<PickUpItemCD>(e) || !em.HasComponent<LocalTransform>(e) || em.GetComponentData<PickUpItemCD>(e).state == PickUpItemState.HasBeenPickedUp) return false;
        if (!AIBody.InventoryCounts(server, e).ContainsKey(IdOf(d.Item))) return false;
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
