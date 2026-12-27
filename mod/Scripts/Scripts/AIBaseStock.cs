// AIBaseStock (game side) — 기지 자원 동기화 K2b (2026-11-14, work/2026-11/2026-11-14-기지자원동기화/design.md 개정 1 1-2 · 2-1 · 3 · 6,
// impl-k1.md 7절; session 코어키퍼-AI-캐릭터). The rules are Unity-free in Core/AIBaseStock.cs (core-tests BSTK · BSTT).
//
// Base chests and loaded base process furnaces are read from the server into shared tables.
// - ReadDue (R1: before the report's team field, AIPlanReport; R2: PlanWorldNow's first line): every base whose last ask is 2 s
//   old (or the base list changed, or never asked) is read for chests and station presence; during a report ("report"), loaded
//   base ProcessResources furnace slots are also read once into StationState.ReportState without touching ShareBoard.Stations
//   or Missed, so team.base, smelt_stations, can_do.smelt, team.shared, and world_facts share one read snapshot. Loaded (R5,
//   share-review-k2 고칠 것 1): the players' KeepAreaLoadedCD circles (Core/AILoadArea) — the base when one start circle holds
//   its whole disk, a row counted missed only when its tile is in a start circle; loaded but not one chest found: kept (Apply's
//   safety). A base not loaded keeps its last values (Stale).
//   K5 결함 2 (live-k5/cause.md, 2026-11-15): the query takes Disabled chests too (the game disables a chest 109 tiles from every
//   PlayerGhost.cameraPosition; 2A), and a miss — and the none-found safety's count — needs the tile / the base in an enable circle
//   (Core AILoadArea.EnableRadius round a cameraPosition, EnablePoints) held as the immediate one (2B).
// - ReadView / ReadOne (R3a: AIBase.NoteOpened, R3b: AIBase.NoteButtonChests before its memory filter, R3c:
//   AIInventory.ShareTakeCap): that chest alone, read again at once.
// - Every chest read clears the 'just taken' records of it, whoever made them (ShareRegistry.ChestRead, review R1): the table
//   shows it now.
// - Upload (UploadMemory, #28): a member's memory of a base chest does not go to the board once that base was read (the table
//   is the base chests' one source); before that it fills the table (Seed, R8). Gone (NoteGone, #32 / G2): a base chest a member
//   saw gone is read again at the next R1 / R2 instead of leaving the board.
// - The table's row facts (Live, ReadMs, Missed, Seeded) stay in State (impl-k1.md 7.1), not on BoardChest; AIShare.BaseChestRows
//   gives copies with them (G3).
// - The facility ledger (AIFacilityBook): its rows' tiles are watched with the table's (NoteHold), its rows of a base keep the none-found
//   safety on, and each base read is handed to it (Add), looked at once all are applied (Look).
// - Cost: AIFrameProf "basestock.read" (R1 · R2; "facility.look" inside it) and "basestock.one" (R3).
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIBaseStockReader
{
    public static readonly BaseStockState State = new BaseStockState();
    public static readonly BaseStationState StationState = new BaseStationState();
    private static readonly Dictionary<ObjectID, (bool accept, bool process, bool pot)> _stationClass = new Dictionary<ObjectID, (bool, bool, bool)>();
    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Who => AIAgent.Cur != null ? AIAgent.Cur.Name : "";

    // which base a tile is of: the one base judgement (AIShareBases.InBase through Core AIBaseStock.BaseOf = IndexAt's order); null: none
    public static string BaseOf(int x, int y) => AIBaseStock.BaseOf(AIShare.SharedBases(), null, x, y);

    private static BoardChest Row(World server, AIBase.ChestView v, int2 t)
    {
        var r = new BoardChest { Key = AIPlaces.ObjectId("chest", v.id.ToString(), t.x, t.y), X = t.x, Y = t.y, Opened = true, Free = v.free, Slots = v.slots, Stacks = v.stacks, Odd = Odd(server, v) };
        foreach (var kv in v.items) r.Items[kv.Key.ToString()] = kv.Value;
        return r;
    }
    // the chest's gear that is upgraded, reinforced or broken, a row for each piece (null: none)
    private static List<(string Item, int Variation, int State)> Odd(World server, AIBase.ChestView v)
    {
        if (v.free >= v.slots) return null;
        List<(string Item, int Variation, int State)> l = null;
        var buf = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(v.entity, true);
        for (int i = v.start; i < v.start + v.slots && i < buf.Length; i++)
        {
            var x = buf[i]; if (x.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(x.objectID, x.variation);
            if (info == null || !AIChestSort.IsGearType((int)info.objectType)) continue;
            int state = AIGearCalc.State(x.amount, AIGearState.MaxDurability(x));
            if (x.variation > 0 || state != 0) (l = l ?? new List<(string Item, int Variation, int State)>()).Add((x.objectID.ToString(), x.variation, state));
        }
        return l;
    }

    // ---- R1 · R2
    public static void ReadDue(World server, string why)
    {
        if (string.Equals(why, "report", StringComparison.Ordinal))
            AIBaseStationSync.BeginReportRead(StationState);
        if (server == null) return;
        try { using (AIFrameProf.S("basestock.read")) Read(server, why, false); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: read failed (the table keeps its last values)", e); }
    }
    private static void Read(World server, string why, bool force)
    {
        var bases = AIShare.SharedBases(); long now = NowMs;
        bool isReport = string.Equals(why, "report", StringComparison.Ordinal);
        bool anyDue = false;
        foreach (var b in bases) if (force || AIBaseStock.Due(State, b.Id, now) || AIBaseStationSync.IsForced(StationState, b.Id)) { anyDue = true; break; }
        if (!anyDue && (!isReport || bases.Count == 0)) return;
        // Loaded check uses players' KeepAreaLoadedCD circles (Core/AILoadArea).
        var circles = Circles(server);
        bool IsBaseLoaded(ShareBase b)
        {
            bool loaded = AILoadArea.BaseIn(circles, AIBaseArea.ShareBox(b), b.X, b.Y, AIShareRules.BaseChestRadius);
            return loaded;
        }
        AIBaseStationSync.SelectReadTargets(
            bases, State, StationState, isReport, force, now,
            IsBaseLoaded,
            out var due, out var ids, out var loadedBases, out var slotIds);
        if (due.Count == 0 && slotIds.Count == 0) return;
        var read = new Dictionary<string, List<BoardChest>>(StringComparer.Ordinal);
        var stations = new Dictionary<string, List<BoardStation>>(StringComparer.Ordinal);
        foreach (var id in ids) { read[id] = new List<BoardChest>(); stations[id] = new List<BoardStation>(); }
        var slotReads = new Dictionary<string, List<BoardStation>>(StringComparer.Ordinal);
        foreach (var id in slotIds) slotReads[id] = new List<BoardStation>();
        var disabled = new Dictionary<string, int>(StringComparer.Ordinal);
        var em = server.EntityManager;
        if (due.Count > 0)
        {
            foreach (var e in ChestEntities(server))
            {
                var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                string id = BaseOf(t.x, t.y);
                if (id == null || !ids.Contains(id)) continue;   // G5: the buffer only of a chest of a base being read
                var v = AIBase.View(server, e, float3.zero);
                if (v == null) continue;
                read[id].Add(Row(server, v, t));
                if (em.HasComponent<Disabled>(e)) { disabled.TryGetValue(id, out int dn); disabled[id] = dn + 1; }
            }
        }
        var deferredBases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in StationEntities(server))
        {
            var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            string id = BaseOf(t.x, t.y);
            if (id == null || (!ids.Contains(id) && !slotIds.Contains(id))) continue;
            var oid = em.GetComponentData<ObjectDataCD>(e).objectID;
            var cls = TryClassifyStation(server, oid, out bool process, out bool pot);
            if (cls == StationClass.Defer) { if (ids.Contains(id)) deferredBases.Add(id); continue; }
            if (cls != StationClass.Accept) continue;
            if (ids.Contains(id))
            {
                string kind = oid.ToString();
                stations[id].Add(new BoardStation { Key = AIPlaces.ObjectId("station", kind, t.x, t.y), Kind = kind, X = t.x, Y = t.y, SeenMs = now, Process = process, Pot = pot });
            }
            if (process && !pot && slotIds.Contains(id) && AISmelt.TryReadBaseReportState(server, e, oid, t, now, out var slotState))
                slotReads[id].Add(slotState);
        }
        if (due.Count > 0)
        {
            var cams = EnablePoints(server);
            NoteHold(circles, cams, now);
            var tileMiss = TileMiss(circles, cams, now);
            var facts = AIFacilityBook.Begin(server, now);
            foreach (var b in due)
            {
                var was = State.Get(b.Id); bool wasStale = was != null && was.Stale, wasRead = was != null && was.Read;
                bool loaded = loadedBases.Contains(b.Id);
                bool settled = Hold.Held("base:" + b.Id, now);
                var rows = read[b.Id];
                disabled.TryGetValue(b.Id, out int off);
                var res = AIBaseStock.Apply(AIShare.Board, State, b.Id, rows, loaded, tileMiss, BaseOf, now, settled, off, AIFacilityBook.Rows(facts, b.Id, FacilityKind.Chest));
                var sres = AIBaseStationSync.Apply(AIShare.Board, StationState, b.Id, stations[b.Id], loaded, tileMiss, BaseOf, now, settled, deferredBases.Contains(b.Id), AIFacilityBook.Rows(facts, b.Id, FacilityKind.Station));
                AIFacilityBook.Add(server, facts, b.Id, rows, stations[b.Id], settled, !res.Unloaded, !sres.Unloaded && !sres.Deferred);
                if (!res.Unloaded) foreach (var r in rows) AIShare.Registry.ChestRead(r.Key);   // review R1
                _disabledWas.TryGetValue(b.Id, out int offWas); _disabledWas[b.Id] = res.Unloaded ? offWas : off;
                if (res.RevUp || res.Missed.Count > 0 || res.Unloaded != wasStale || !wasRead && !res.Unloaded || force || !res.Unloaded && off != offWas)
                    AIPlayerSpikeMod.Log($"{res.Log}{(res.NoneFound || res.Added.Count > 0 ? $" cams {CameraWords(server)}" : "")} [{why}{(Who != "" ? ", " + Who : "")}]");
            }
            AIFacilityBook.Look(server, facts, tileMiss);
        }
        foreach (var id in slotIds)
            AIBaseStationSync.ApplyReportStates(AIShare.Board, StationState, id, slotReads[id], BaseOf, markFresh: isReport, existingOnly: !ids.Contains(id));
    }
    // the disabled count of each base's last read, so a read line shows when it changes (live-k5: S4 '(1 disabled)')
    private static readonly Dictionary<string, int> _disabledWas = new Dictionary<string, int>(StringComparer.Ordinal);

    // a tile surely loaded: inside an immediate circle and an enable circle, held so (Hold) — only there is a thing not found a miss
    private static Func<int, int, bool> TileMiss(List<LoadCircle> circles, List<(float X, float Y)> cams, long now) =>
        (x, y) => AILoadArea.TileIn(circles, x, y, LoadRing.Immediate) && AILoadArea.EnableIn(cams, x, y) && Hold.Held($"tile:{x},{y}", now);
    internal static Func<int, int, bool> TileMissNow(World server) => TileMiss(Circles(server), EnablePoints(server), NowMs);

    private static Func<int, int, bool> SpillAreaSure(List<LoadCircle> circles, List<(float X, float Y)> cams, long now)
    {
        const int R = AIFacilityLines.GroundTiles;
        return (x, y) => AILoadArea.RectIn(circles, x - R, y - R, x + R, y + R, LoadRing.Immediate)
            && AILoadArea.EnableRectIn(cams, x - R, y - R, x + R, y + R)
            && Hold.Held($"spill:{x},{y}", now);
    }
    internal static Func<int, int, bool> SpillAreaSureNow(World server) => SpillAreaSure(Circles(server), EnablePoints(server), NowMs);
    internal static Func<int, int, bool> SpillAreaLiveNow(World server)
    {
        const int R = AIFacilityLines.GroundTiles;
        var circles = Circles(server);
        var cams = EnablePoints(server);
        return (x, y) => AILoadArea.RectIn(circles, x - R, y - R, x + R, y + R, LoadRing.Immediate)
            && AILoadArea.EnableRectIn(cams, x - R, y - R, x + R, y + R);
    }

    // '몇 초 이어진 뒤' (Core LoadHold): every base disk, every table row tile and every facility ledger row tile, looked at once a second
    // (Watch, from AIShare.Tick) and at every read, inside an immediate circle and an enable circle (K5 결함 2B) or not
    public static readonly LoadHold Hold = new LoadHold();
    private static long _watchAt;
    private static void NoteHold(List<LoadCircle> circles, List<(float X, float Y)> cams, long now)
    {
        foreach (var b in AIShare.SharedBases()) { var box = AIBaseArea.ShareBox(b); Hold.Note("base:" + b.Id, AILoadArea.BaseIn(circles, box, b.X, b.Y, AIShareRules.BaseChestRadius, LoadRing.Immediate) && AILoadArea.EnableBaseIn(cams, box, b.X, b.Y, AIShareRules.BaseChestRadius), now); }   // C8: a base with a range by its box
        foreach (var c in AIShare.Board.Chests.Values) if (BaseOf(c.X, c.Y) != null) Hold.Note($"tile:{c.X},{c.Y}", AILoadArea.TileIn(circles, c.X, c.Y, LoadRing.Immediate) && AILoadArea.EnableIn(cams, c.X, c.Y), now);
        foreach (var s in AIShare.Board.Stations.Values) if (BaseOf(s.X, s.Y) != null) Hold.Note($"tile:{s.X},{s.Y}", AILoadArea.TileIn(circles, s.X, s.Y, LoadRing.Immediate) && AILoadArea.EnableIn(cams, s.X, s.Y), now);
        foreach (var o in AIFacilityBook.Standing()) if (BaseOf(o.X, o.Y) != null) Hold.Note($"tile:{o.X},{o.Y}", AILoadArea.TileIn(circles, o.X, o.Y, LoadRing.Immediate) && AILoadArea.EnableIn(cams, o.X, o.Y), now);
        const int spillR = AIFacilityLines.GroundTiles;
        foreach (var (sx, sy) in AIFacilityBook.SpillTiles())
        {
            bool areaIn = AILoadArea.RectIn(circles, sx - spillR, sy - spillR, sx + spillR, sy + spillR, LoadRing.Immediate)
                && AILoadArea.EnableRectIn(cams, sx - spillR, sy - spillR, sx + spillR, sy + spillR);
            Hold.Note($"spill:{sx},{sy}", areaIn, now);
            Hold.Note($"tile:{sx},{sy}", AILoadArea.TileIn(circles, sx, sy, LoadRing.Immediate) && AILoadArea.EnableIn(cams, sx, sy), now);
        }
    }
    public static void Watch(World server)
    {
        using var prof = AIFrameProf.D("basestock", "watch");
        if (server == null || !AIBase.BasesLoaded(AIPlayerSpikeMod.WorldId)) return;   // where the bases are is not read yet
        RangeWatch();
        long now = NowMs;
        if (now - _watchAt < 1000 && now >= _watchAt) return;
        _watchAt = now;
        try { using (AIFrameProf.S("basestock.watch")) NoteHold(Circles(server), EnablePoints(server), now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: load watch failed", e); }
    }

    // the base design moves' watch (AIBaseTidyWatch): which tiles are surely loaded now — inside an immediate circle and an enable circle,
    // as a chest tile's miss is counted (tileMiss) — read once a look; and each watched key held so without a break for LoadHold.HoldMs
    private static readonly LoadHold MoveHold = new LoadHold();
    public static Func<int, int, bool> SureTiles(World server)
    {
        var circles = Circles(server); var cams = EnablePoints(server);
        return (x, y) => AILoadArea.TileIn(circles, x, y, LoadRing.Immediate) && AILoadArea.EnableIn(cams, x, y);
    }
    public static bool MoveHeld(string key, bool inside, long nowMs) => MoveHold.Note(key, inside, nowMs);
    public static void MoveHoldClear() => MoveHold.Clear();

    // every chest-kind entity (InventoryAutoTransferEnabledCD + LocalTransform), Disabled ones too: a chest further than 109 tiles from every
    // PlayerGhost.cameraPosition is Disabled by the game's DisableEntitiesSystem — the entity and its buffer stay, a default query leaves it
    // out (as AIPlayerSpikeMod.LogAllServerPlayers). A destroyed entity is in no query (AIBase.View leaves out EntityDestroyedCD). The table's
    // read and the base design moves' watch (AIBaseTidyWatch) read the chests with it.
    public static List<Entity> ChestEntities(World server)
    {
        var l = new List<Entity>();
        var em = server.EntityManager;
        var desc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (var q = em.CreateEntityQuery(desc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents) l.Add(e);
        return l;
    }

    // Cattle carry a crafting component too: no facility, standing or dead.
    internal static bool IsCattle(EntityManager em, Entity e) => em.HasComponent<CraftingCD>(e) && em.GetComponentData<CraftingCD>(e).craftingType == CraftingType.Cattle;

    // Queries active and disabled crafting or facility entities on the server, excluding players, destroyed entities, and cattle.
    internal static List<Entity> StationEntities(World server)
    {
        var l = new List<Entity>();
        var seen = new HashSet<Entity>();
        var em = server.EntityManager;
        var craftDesc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<CraftingCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (var q = em.CreateEntityQuery(craftDesc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (IsCattle(em, e)) continue;
                if (seen.Add(e)) l.Add(e);
            }
        var bufDesc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<CanCraftObjectsBuffer>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (var q = em.CreateEntityQuery(bufDesc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (IsCattle(em, e)) continue;
                if (seen.Add(e)) l.Add(e);
            }
        var powerDesc = new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<Pug.Automation.ElectricityCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        };
        using (var q = em.CreateEntityQuery(powerDesc))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                var elec = em.GetComponentData<Pug.Automation.ElectricityCD>(e);
                if (elec.sourceEnergy <= 1 || elec.blocksElectricityOnSpecificVariation) continue;
                if (seen.Add(e)) l.Add(e);
            }
        return l;
    }

    internal enum StationClass { Defer, Reject, Accept }

    // Classifies station kinds once the game database is loaded; defers without caching while ObjectInfo or DB is unavailable.
    internal static StationClass TryClassifyStation(World server, ObjectID id, out bool process, out bool pot)
    {
        process = pot = false;
        if (id == ObjectID.None) return StationClass.Reject;
        if (_stationClass.TryGetValue(id, out var cached)) { process = cached.process; pot = cached.pot; return cached.accept ? StationClass.Accept : StationClass.Reject; }
        if (PugDatabase.GetObjectInfo(id) == null || !AICook.IsDbReady(server)) return StationClass.Defer;
        if (!AIPlaceGoal.TryIsSharedBaseFacility(server, id, out bool shared)) return StationClass.Defer;
        process = AISmelt.IsProcessStation(server, id);
        pot = AICook.IsPotItem(server, id);
        bool accept = shared || process || pot;
        _stationClass[id] = (accept, process, pot);
        return accept ? StationClass.Accept : StationClass.Reject;
    }

    // every KeepAreaLoadedCD entity's circles round its tile (UnloadToSerializeWorldSystem: Position.RoundToInt2() = AIBody.TileOf)
    public static List<LoadCircle> Circles(World server)
    {
        var l = new List<LoadCircle>();
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<KeepAreaLoadedCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var k = em.GetComponentData<KeepAreaLoadedCD>(e); var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                l.Add(new LoadCircle(t.x, t.y, k.KeepLoadedRadius, k.StartLoadRadius, k.ImmediateLoadRadius));
            }
        return l;
    }
    // K5 결함 2B: the centres of the game's enable circles — every PlayerGhost's cameraPosition (x, z), by the default query as
    // DisableEntitiesSystem's own (enabled players only: one who left is Disabled and gives no circle)
    public static List<(float X, float Y)> EnablePoints(World server)
    {
        var l = new List<(float X, float Y)>();
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents) { var c = em.GetComponentData<PlayerGhost>(e).cameraPosition; l.Add((c.x, c.y)); }
        return l;
    }
    // the diagnostic of live-k5/cause.md 2-4 (the one 'new' at 150 tiles): every PlayerGhost.cameraPosition with its name,
    // "[Claude (-82.0,32.0) · Host (-230.0,32.0)]"
    private static string CameraWords(World server)
    {
        try
        {
            var em = server.EntityManager; var parts = new List<string>();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    var c = em.GetComponentData<PlayerGhost>(e).cameraPosition;
                    string name = em.HasComponent<PlayerCustomizationCD>(e) ? em.GetComponentData<PlayerCustomizationCD>(e).customization.name.ToString() : "?";
                    parts.Add($"{name} ({AIFmt.F(c.x, 1)},{AIFmt.F(c.y, 1)})");
                }
            return $"[{string.Join(" · ", parts)}]";
        }
        catch (Exception e) { return $"[? {e.GetType().Name}]"; }
    }

    // ---- R3a · R3b · R3c: one chest, at once
    public static void ReadView(AIBase.ChestView v, World server, string why)
    {
        if (v == null) return;
        try
        {
            using (AIFrameProf.S("basestock.one"))
            {
                var t = AIBody.TileOf(v.pos);
                if (BaseOf(t.x, t.y) == null) return;
                var row = Row(server, v, t);
                var res = AIBaseStock.ApplyOne(AIShare.Board, State, row, BaseOf, NowMs);
                AIShare.Registry.ChestRead(row.Key);   // review R1
                if (res.Log != "") AIPlayerSpikeMod.Log($"{res.Log} [{why}{(Who != "" ? ", " + Who : "")}]");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: one chest read failed", e); }
    }
    public static void ReadOne(World server, Entity chest, string why)
    {
        if (server == null || chest == Entity.Null) return;
        AIBase.ChestView v = null;
        try { if (server.EntityManager.Exists(chest)) v = AIBase.View(server, chest, float3.zero); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: one chest view failed", e); return; }
        ReadView(v, server, why);
    }
    public static void ReadChests(World server, List<Entity> chests, string why)
    {
        if (chests == null) return;
        foreach (var e in chests) ReadOne(server, e, why);
    }

    // ---- the board's other writers (#28, #32, R6)
    // UploadMemory: true when this memory row of a base chest is the table's business (seeded before the base's first read,
    // else left out); false: put it on the board as before (a chest of no base)
    public static bool Upload(BoardChest bc)
    {
        if (bc == null) return false;
        try   // share-review-k2 고칠 것 2: UploadMemory runs unguarded inside AIShare.Tick — a failure here puts the row on the board as before
        {
            var way = AIBaseStock.UploadWayOf(State, BaseOf, bc.X, bc.Y, out string id);
            if (way == AIBaseStock.UploadWay.Put) return false;
            if (way == AIBaseStock.UploadWay.Seed)
            {
                var res = AIBaseStock.Seed(AIShare.Board, State, id, new[] { bc }, BaseOf);
                if (res.RevUp) AIPlayerSpikeMod.Log($"BASESTOCK base {id}: never read, {bc.Key} seeded from {bc.SeenBy}'s memory, rev {res.Rev}");
            }
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: upload failed (the memory row goes on the board as before)", e); return false; }
    }
    // Schedules a base reread when a base chest or station is reported gone, instead of dropping it immediately.
    public static bool GoneIsReread(string key)
    {
        if (AIBaseStock.GoneReread(State, key, BaseOf, out string id))
        {
            AIPlayerSpikeMod.Log($"BASESTOCK base {id}: {key} seen gone by {Who} — read again at the next report / plan (not dropped from the board)");
            return true;
        }
        if (AIBaseStationSync.GoneReread(StationState, key, BaseOf, out string sid))
        {
            AIPlayerSpikeMod.Log($"BASESTOCK base {sid}: {key} seen gone by {Who} — read again at the next report / plan (not dropped from the board)");
            return true;
        }
        return false;
    }
    // 기지범위 C8 + basestock (검수 c8bstk 확인 2): the shared range snapshot (AIBaseArea.ShareNow) is another reference — BaseOf may
    // answer otherwise, as when the base list changes: rows now of no base go, every base is read at the next R1 / R2 (R6). Looked at
    // every frame from Watch (game thread); the first look with no range does nothing.
    private static object _rangeSeen;
    private static void RangeWatch()
    {
        var share = AIBaseArea.ShareNow;
        if (ReferenceEquals(share, _rangeSeen)) return;
        _rangeSeen = share;
        try
        {
            var gone = AIBaseStock.Prune(AIShare.Board, State, BaseOf);
            AIBaseStationSync.Prune(AIShare.Board, StationState, BaseOf);
            AIPlayerSpikeMod.Log($"BASESTOCK base range changed: {(gone.Count > 0 ? $"{gone.Count} rows of no base dropped ({string.Join(" ", gone)})" : "no row dropped")}; every base read at the next report / plan");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: range prune failed", e); }
    }
    // AIShare.BasesChanged: rows now of no base go, every base is read at the next R1 / R2 (R6)
    public static void BasesChanged()
    {
        try
        {
            var gone = AIBaseStock.Prune(AIShare.Board, State, BaseOf);
            AIBaseStationSync.Prune(AIShare.Board, StationState, BaseOf);
            AIPlayerSpikeMod.Log($"BASESTOCK bases changed: {(gone.Count > 0 ? $"{gone.Count} rows of no base dropped ({string.Join(" ", gone)})" : "no row dropped")}; every base read at the next report / plan");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: prune failed", e); }
    }

    public static void NoteReportSize(int reportId, string teamJson, string baseFields)
    {
        try
        {
            int chests = AIBaseStock.FieldChars(baseFields, "\"chests\":["), team = AIBaseStock.FieldChars(teamJson, "\"base\":[");
            AIPlayerSpikeMod.Log($"BASESTOCK {Who}: report #{reportId} team.base {team} chars, chests {chests} chars, sum {team + chests}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: report size failed", e); }
    }

    // ---- TEST ONLY /ai basestock [read] (behind testcmds.on like /ai share): the table as it is; read: read every base now
    public static void Command(World server, Entity player, string[] parts)
    {
        bool readNow = parts.Length > 2 && parts[2] == "read";
        if (parts.Length > 3 || parts.Length == 3 && !readNow) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai basestock [read]"); return; }
        if (readNow)
            try { using (AIFrameProf.S("basestock.read")) Read(server, "command", true); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: read failed", e); }
        long now = NowMs; var bases = AIShare.SharedBases(); var rows = AIBaseStock.Rows(AIShare.Board, State, BaseOf);
        var lines = new List<string> { $"[시험용] 기지 자원 표: 켬, 행 {rows.Count}, 전체 rev {State.Rev}" };
        foreach (var b in bases)
        {
            var s = State.Get(b.Id); int n = rows.FindAll(r => r.Base == b.Id).Count;
            lines.Add($"{b.Label} {b.Id}: {AIBaseStock.Head(n, s, now)}, rev {s?.Rev ?? 0}{(s != null && s.Forced ? ", 다음에 읽음(기지 바뀜)" : "")}");
        }
        int shown = 0;
        foreach (var r in rows)
        {
            if (shown++ >= 12) { lines.Add($"… {rows.Count - 12}개 더(Player.log)"); break; }
            lines.Add($"  {r.Row.Key} {(r.Live ? "읽음" : r.Seeded ? "기억 값" : "기억 행")}{(r.Missed > 0 ? $" 못 찾음 {r.Missed}" : "")}: {AIShareBoard.ChestState(r.Row, r.Live ? AIBaseStock.Ago(now, r.ReadMs) : "")}");
        }
        foreach (var l in lines) AIPlayerSpikeMod.Reply(l);
        AIPlayerSpikeMod.Log($"TEST-ONLY basestock: {string.Join(" | ", lines)} | all rows: {string.Join(" · ", rows.ConvertAll(r => $"{r.Row.Key}{(r.Live ? "" : r.Seeded ? " seeded" : " memory")} m{r.Missed}"))}");
    }
}
