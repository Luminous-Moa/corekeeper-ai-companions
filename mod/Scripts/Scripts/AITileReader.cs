// AITileReader — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.Text;
using Pug.UnityExtensions;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

// ------------------------------------------------------------------------------------------ tiles

// Reads the server's tile map through the EntityManager (SubMapRegistry + SubMapLayerBuffer), same data as the
// game's TileAccessor. Unloaded areas read as the game's default tile (wall, tileset 2), as in TileAccessor.
// 칸 읽기 빠른 길 (2026-11-13, tileread-impl-1.md): the same facts with less work per cell.
// - A sub map's layer buffer is looked up once (registry, Exists, HasBuffer, GetBuffer) and kept while nothing in the
//   world can have moved or rewritten it: no system ran (GlobalSystemVersion) and no structural change happened
//   (EntityOrderVersion) since. Either changing drops every kept buffer, so a reader kept across frames (FrontierJob)
//   or across main-thread code reads as if it were new. GetBuffer (read only) still completes the buffer's writers
//   before the first read of a sub map; a new writer can only be scheduled by a system update, which drops the cache.
// - One pass over the layers gives the wall, the ore, the top tile and the first big root (Read / Cell); HasWall,
//   Walkable and Top no longer build a List. Layers keeps its List for the callers that list layers. A layer is read
//   through a read-only span of the buffer (one 520-byte copy per layer instead of two).
// - The registry query is made once per world (AIReadQuery) instead of made and disposed for every reader.
// - 칸 읽기 빠른 길 2 (tileread2-impl-1.md): Cell also says whether a fence, an immune, a dug-up or a watered ground layer
//   is there (DoorWall, IsImmune, IsDug, IsWatered), and Read(p, out c, layers) adds the cell's layers in buffer order to
//   the caller's list (what Layers gives) in the same pass, for the callers that list every cell's layers (the
//   observation, the scene warm-up) without a new List per cell. Nothing more is kept: the same buffers, the same way.
// - 칸 읽기 빠른 길 3 (tileread3-impl.md): TEST ONLY (testcmds.on) a kept buffer is taken again every AITileReadWatch.Every-th
//   reuse and its pointer and length compared with the kept alias (AITileReadWatch: "TILEREAD STALE" when they differ —
//   the premise above broke). Off, nothing of it runs but the switch's test. AIReadQuery disposes the query of the world
//   it leaves when that world is still alive.
public class AITileReader
{
    private readonly EntityManager _em;
    private NativeParallelHashMap<int2, Entity> _map;
    public readonly bool Ok;

    // Layers: the buffer's elements as an alias (DynamicBuffer.AsNativeArray), read by ref through a span: a 520-byte layer
    // is copied once per read (buf[i].data copied it twice). Valid exactly as long as the buffer it came from.
    // Sub: the sub map entity the buffer is of (for the TEST ONLY watch, which takes the buffer again)
    private struct SubMap { public bool Has; public NativeArray<SubMapLayerBuffer> Layers; public Entity Sub; }
    private bool _stampSet;
    private uint _stampSystems;
    private int _stampOrder;
    private bool _lastSet, _lastHas;
    private int2 _lastKey;
    private NativeArray<SubMapLayerBuffer> _lastLayers;
    private Entity _lastSub;
    private Dictionary<int2, SubMap> _subs;
    private int _watchReuses;   // TEST ONLY: kept-buffer reuses since this reader's last watch check

    // A report owns its query and reads without updating shared query, profiling or watch state.
    private readonly bool _reportRead;
    internal AITileReader(EntityManager em)
    {
        _em = em;
        _reportRead = true;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<SubMapRegistry>()))
            if (q.CalculateEntityCount() == 1)
            {
                _map = q.GetSingleton<SubMapRegistry>().IndexToEntity;
                Ok = _map.IsCreated;
            }
    }

    public AITileReader(World server)
    {
        _em = server.EntityManager;
        var q = AIReadQuery<SubMapRegistry>.Of(server);
        using (new AIFrameProf.Scope(ProfRegistry))   // waitdiag (wait-frames.md 5절 4): GetSingleton completes the registry's writers
        {
            if (q.CalculateEntityCount() == 1)
            {
                _map = q.GetSingleton<SubMapRegistry>().IndexToEntity;
                Ok = _map.IsCreated;
            }
        }
    }

    // waitdiag: the frame profiler's ids of the two sync points (tile.registry: the registry singleton; tile.getbuf: a sub
    // map's GetBuffer, which completes the jobs that write its layers), made once
    private static int _profRegistry = -1, _profGetBuf = -1;
    private static int ProfRegistry => _profRegistry >= 0 ? _profRegistry : (_profRegistry = AIFrameProf.Id("tile.registry"));
    private static int ProfGetBuf => _profGetBuf >= 0 ? _profGetBuf : (_profGetBuf = AIFrameProf.Id("tile.getbuf"));

    // What one cell holds, from one pass over its layers in buffer order (the default tile alone when no layer is set):
    // Wall = the last wall layer, OreTileset = the last ore layer's, Top = the first layer of the highest surface priority
    // (default(TileCD) when none is above it), Root = the first big-root layer. The same values HasWall / Top / Layers gave.
    // HasFence / HasImmune / HasWatered: some layer is a fence / immune / wateredGround. HasDug: some layer is dugUpGround or
    // wateredGround (AIFarm.IsDug's rule). The default tile (a wall) sets none of them, as a Layers scan finds none there.
    // Optional damage-floor layer predicate bound at mod startup so standalone tile-read builds stay dependency-free.
    internal static Func<int, int, bool> DamageFloorPredicate;

    public struct Cell
    {
        public bool HasWall, HasOre, HasRoot;
        public bool HasFence, HasImmune, HasDug, HasWatered;
        public bool HasWater, HasBridge;   // crossfill2 C3: some layer is water (lava too) / a bridge — water over ground (no bridge) the body does not pass
        public bool HasDamageFloor;
        public TileCD Wall, Top, Root;
        public bool ShutsLine => HasWall
            || Top.tileType == TileType.wall
            || Top.tileType == TileType.thinWall
            || Top.tileType == TileType.greatWall
            || Top.tileType == TileType.ancientCrystal;
        public int OreTileset;
        internal int TopPriority;
        public bool Walkable => Top.tileType.IsWalkableTile();
    }

    public void Read(int2 p, out Cell c)
    {
        c = default;
        c.OreTileset = -1;
        c.TopPriority = default(TileCD).tileType.GetSurfacePriority();   // Top starts as default(TileCD), as before
        int2 key = (p & -64) >> 6;
        bool any = false;
        if (SubMapOf(key, out var layers))
        {
            int2 local = p - key * 64;
            var span = layers.AsReadOnlySpan();
            for (int i = 0; i < span.Length; i++)
            {
                SubMapLayer l = span[i].data;
                if (l.GetByRef(local)) { Add(ref c, l.layer); any = true; }
            }
        }
        if (!any) Add(ref c, TileAccessor.DefaultTile);
    }

    // Read, and the cell's layers added to `layers` in buffer order (the default tile alone when no layer is set): what
    // Layers(p) returns, without a new List. The caller clears the list when it wants this cell's layers alone. Kept apart
    // from Read(p, out c) so the planner's per-cell read has no list check.
    public void Read(int2 p, out Cell c, List<TileCD> layers)
    {
        c = default;
        c.OreTileset = -1;
        c.TopPriority = default(TileCD).tileType.GetSurfacePriority();
        int2 key = (p & -64) >> 6;
        bool any = false;
        if (SubMapOf(key, out var buf))
        {
            int2 local = p - key * 64;
            var span = buf.AsReadOnlySpan();
            for (int i = 0; i < span.Length; i++)
            {
                SubMapLayer l = span[i].data;
                if (l.GetByRef(local)) { Add(ref c, l.layer); layers.Add(l.layer); any = true; }
            }
        }
        if (!any) { Add(ref c, TileAccessor.DefaultTile); layers.Add(TileAccessor.DefaultTile); }
    }

    private static void Add(ref Cell c, TileCD t)
    {
        switch (t.tileType)
        {
            case TileType.wall: c.Wall = t; c.HasWall = true; break;                         // the last wall
            case TileType.ore: c.HasOre = true; c.OreTileset = t.tileset; break;             // the last ore
            case TileType.bigRoot: if (!c.HasRoot) { c.Root = t; c.HasRoot = true; } break;  // the first big root
            case TileType.fence: c.HasFence = true; break;
            case TileType.immune: c.HasImmune = true; break;
            case TileType.dugUpGround: c.HasDug = true; break;
            case TileType.wateredGround: c.HasDug = true; c.HasWatered = true; break;
            case TileType.water: c.HasWater = true; break;   // crossfill2 C3
            case TileType.bridge: c.HasBridge = true; break;
        }
        if (!c.HasDamageFloor && DamageFloorPredicate != null && DamageFloorPredicate((int)t.tileType, t.tileset)) c.HasDamageFloor = true;
        int priority = t.tileType.GetSurfacePriority();
        if (priority > c.TopPriority) { c.Top = t; c.TopPriority = priority; }
    }

    // The sub map's layer buffer, kept while the world cannot have changed it (see the class comment).
    private bool SubMapOf(int2 key, out NativeArray<SubMapLayerBuffer> layers)
    {
        uint systems = _em.GlobalSystemVersion;
        int order = _em.EntityOrderVersion;
        if (!_stampSet || systems != _stampSystems || order != _stampOrder)
        {
            _stampSet = true; _stampSystems = systems; _stampOrder = order;
            _lastSet = false; _lastLayers = default;
            _subs?.Clear();
        }
        else if (_lastSet && key.x == _lastKey.x && key.y == _lastKey.y)
        {
            if (!_reportRead && AITestSwitches.Test && _lastHas) WatchLast(key);   // TEST ONLY (testcmds.on): the kept buffer against the live one
            layers = _lastLayers; return _lastHas;
        }
        if (_subs == null) _subs = new Dictionary<int2, SubMap>();
        if (!_subs.TryGetValue(key, out SubMap s))
        {
            Entity sub = Entity.Null;
            s.Has = Ok && _map.TryGetValue(key, out sub) && _em.Exists(sub) && _em.HasBuffer<SubMapLayerBuffer>(sub);
            if (s.Has && _reportRead) s.Layers = _em.GetBuffer<SubMapLayerBuffer>(sub, true).AsNativeArray();
            else if (s.Has) using (new AIFrameProf.Scope(ProfGetBuf)) s.Layers = _em.GetBuffer<SubMapLayerBuffer>(sub, true).AsNativeArray();   // waitdiag: tile.getbuf
            s.Sub = sub;
            _subs.Add(key, s);
        }
        else if (!_reportRead && AITestSwitches.Test && s.Has && Watch(key, ref s)) _subs[key] = s;   // TEST ONLY (testcmds.on), as above
        _lastSet = true; _lastKey = key; _lastHas = s.Has; _lastLayers = s.Layers; _lastSub = s.Sub;
        layers = s.Layers;
        return s.Has;
    }

    // 기지범위LLM S2 (AIBaseAreaRead): is the tile's sub map loaded (in the registry, with its layer buffer), and if it is, does
    // the tile have no layer set (bare: Read / Layers give the default tile there, the branch above). Reads nothing else and
    // keeps nothing new: the same sub map lookup as every read (SubMapOf). Not loaded: Read gives the default tile too.
    public bool Loaded(int2 p, out bool bare)
    {
        bare = false;
        int2 key = (p & -64) >> 6;
        if (!SubMapOf(key, out var layers)) return false;
        int2 local = p - key * 64;
        var span = layers.AsReadOnlySpan();
        for (int i = 0; i < span.Length; i++)
        {
            SubMapLayer l = span[i].data;
            if (l.GetByRef(local)) return true;
        }
        bare = true;
        return true;
    }
    // TEST ONLY (testcmds.on; tileread-review.md 지적 1): the cache's premise watched in a live run. Every Every-th reuse of
    // a kept buffer the sub map's buffer is taken again (Exists, HasBuffer, GetBuffer read only) and compared with the kept
    // alias by NativeArray.Equals (the game's CoreModule: m_Buffer and m_Length). A difference — the buffer moved, grew or is
    // gone while neither version moved — is one "TILEREAD STALE" line (AITileReadWatch), and the reader goes on with what
    // it took now (what a reader made new would read). Equal: nothing changes. True when s changed.
    private bool Watch(int2 key, ref SubMap s)
    {
        if (++_watchReuses < AITileReadWatch.Every) return false;
        _watchReuses = 0;
        bool alive = _em.Exists(s.Sub) && _em.HasBuffer<SubMapLayerBuffer>(s.Sub);
        var now = alive ? _em.GetBuffer<SubMapLayerBuffer>(s.Sub, true).AsNativeArray() : default;
        bool same = alive && now.Equals(s.Layers);
        AITileReadWatch.Checked(key, same, alive, s.Layers.Length, alive ? now.Length : -1, _stampSystems, _stampOrder);
        if (same) return false;
        s.Has = alive; s.Layers = now;
        return true;
    }
    private void WatchLast(int2 key)
    {
        var s = new SubMap { Has = _lastHas, Layers = _lastLayers, Sub = _lastSub };
        if (!Watch(key, ref s)) return;
        _lastHas = s.Has; _lastLayers = s.Layers;
        _subs[key] = s;
    }

    public List<TileCD> Layers(int2 p)
    {
        var list = new List<TileCD>(4);
        int2 key = (p & -64) >> 6;
        if (!SubMapOf(key, out var layers))
        {
            list.Add(TileAccessor.DefaultTile);
            return list;
        }
        int2 local = p - key * 64;
        var span = layers.AsReadOnlySpan();
        for (int i = 0; i < span.Length; i++)
        {
            SubMapLayer l = span[i].data;
            if (l.GetByRef(local)) list.Add(l.layer);
        }
        if (list.Count == 0) list.Add(TileAccessor.DefaultTile);
        return list;
    }

    public TileCD Top(int2 p)
    {
        Read(p, out Cell c);
        return c.Top;
    }

    public bool Walkable(int2 p)
    {
        Read(p, out Cell c);
        return c.Walkable;
    }

    public bool HasWall(int2 p, out TileCD wall, out bool hasOre, out int oreTileset)
    {
        Read(p, out Cell c);
        wall = c.Wall;
        hasOre = c.HasOre;
        oreTileset = c.OreTileset;
        return c.HasWall;
    }
}

// One read-only query per component type and world, made once and kept, as a system keeps its queries, instead of made
// and disposed at every use (every AITileReader: each read step, every 32 validated tiles; each wall-data lookup).
// Made again for another world or when the world disposed it. Main thread only.
// 칸 읽기 빠른 길 3 (tileread-review.md 지적 4): moving to another world disposes the query of the world it leaves when that
// world is still alive, so worlds read in turn do not pile queries up in the one left (a disposed world disposed its own).
// The query is used only inside the call that took it (AITileReader's constructor, AIWallData.TryGetTile).
public static class AIReadQuery<T>
{
    private static World _world;
    private static EntityQuery _query;

    public static EntityQuery Of(World server)
    {
        if (_world != server || !_world.IsCreated || !_world.EntityManager.IsQueryValid(_query))
        {
            if (_world != null && _world != server && _world.IsCreated && _world.EntityManager.IsQueryValid(_query)) _query.Dispose();
            _query = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<T>());
            _world = server;
        }
        return _query;
    }
}

// TEST ONLY (testcmds.on; tileread-review.md 지적 1): what AITileReader's watch saw. Every: reuses of a kept buffer between
// two checks of one reader. A difference is a "TILEREAD STALE" line (the first 20, then every 100th, with the count); a
// "TILEREAD WATCH" line at most once a minute says how many checks were made and how many differed, so a live run shows
// the watch ran (stale 0 is a finding only with checks > 0). Main thread only, as the readers.
public static class AITileReadWatch
{
    public static int Every = 256;
    public static long Checks, Stale;
    private static int _lastSay = Environment.TickCount;

    public static void Checked(int2 key, bool same, bool alive, int keptLength, int nowLength, uint systems, int order)
    {
        Checks++;
        if (!same)
        {
            Stale++;
            if (Stale <= 20 || Stale % 100 == 0)
                AIPlayerSpikeMod.Log($"TILEREAD STALE #{Stale}: sub map ({key.x},{key.y}) {(alive ? "buffer moved or resized" : "entity or buffer gone")} " +
                    $"(kept length {keptLength}, now {nowLength}) while the versions stayed (systems {systems}, order {order}); read again from the live buffer");
        }
        int t = Environment.TickCount;
        if (unchecked(t - _lastSay) >= 60000)
        {
            _lastSay = t;
            AIPlayerSpikeMod.Log($"TILEREAD WATCH: checks {Checks}, stale {Stale} (every {Every} reuses of a kept sub map buffer)");
        }
    }
}

// Wall durability from game data (same method as PathFindSystem.OnStartRunning): wall tileset -> object -> prefab
// -> HealthCD.maxHealth, DamageReductionCD (reduction, maxDamagePerHit, minDamagePerHit).
public static class AIWallData
{
    // Runtime prefab fact; this also covers placed/natural variants without a name-based allowlist.
    public static string RiskText(World server, ObjectID obj) => AIWallRisk.Text(IsExplosive(server, obj));

    // 쓰러진 원인 (2026-11-11): the same prefab fact as a value (AIVitals puts a health drop on a wall's explosion)
    public static bool IsExplosive(World server, ObjectID obj)
    {
        var em = server.EntityManager;
        var prefab = AIGameData.PrimaryPrefab(em, obj, 0);
        return prefab != Entity.Null && em.HasComponent<IsExplosiveCD>(prefab)
            && !em.GetComponentData<IsExplosiveCD>(prefab).ignoreExploding;
    }

    public static bool TryGet(World server, int tileset, out int health, out int reduction, out ObjectID obj)
        => TryGetTile(server, TileType.wall, tileset, out health, out reduction, out _, out _, out obj);
    // the same with the per-hit bounds of its DamageReductionCD (maxPerHit 0: no cap)
    public static bool TryGet(World server, int tileset, out int health, out int reduction, out int maxPerHit, out int minPerHit, out ObjectID obj)
        => TryGetTile(server, TileType.wall, tileset, out health, out reduction, out maxPerHit, out minPerHit, out obj);

    // Maps a wall tileset to its ObjectID without looking up prefab health components.
    internal readonly struct TileMap
    {
        public readonly TileWithTilesetToObjectDataMapCD Data;
        public TileMap(TileWithTilesetToObjectDataMapCD data) { Data = data; }
    }

    internal static bool TryGetWallObject(World server, int tileset, out ObjectID obj, TileMap map)
    {
        obj = ObjectID.None;
        if (server == null || !server.IsCreated || !map.Data.lookup.IsCreated ||
            !map.Data.lookup.TryGetValue((TileType.wall, (Tileset)tileset), out ObjectDataCD od)) return false;
        obj = od.objectID;
        return obj != ObjectID.None;
    }

    public static bool TryGetWallObject(World server, int tileset, out ObjectID obj)
    {
        obj = ObjectID.None;
        if (server == null || !server.IsCreated) return false;
        try
        {
            var lq = AIReadQuery<TileWithTilesetToObjectDataMapCD>.Of(server);
            if (lq.CalculateEntityCount() != 1) return false;
            return TryGetWallObject(server, tileset, out obj, new TileMap(lq.GetSingleton<TileWithTilesetToObjectDataMapCD>()));
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"wall object for tileset {tileset} failed", e);
            return false;
        }
    }

    // Checks whether a wall ObjectID is craftable, caching the world recipe catalog in the caller's reference.
    public static bool IsCraftableWall(World server, Entity player, ObjectID obj, ref HashSet<ObjectID> cache)
    {
        if (obj == ObjectID.None) return false;
        if (cache == null) cache = AIObjects.Craftable(server, player);
        return cache != null && cache.Contains(obj);
    }

    // Reads whether p is on a loaded non-bare sub map and, if so, whether it has a wall and its ObjectID.
    internal static bool TryReadLoadedWall(AITileReader tr, World server, int2 p, out bool loadedTile, out bool hasWall, out ObjectID obj)
    {
        loadedTile = false; hasWall = false; obj = ObjectID.None;
        if (tr == null || !tr.Ok) return false;
        bool loaded = tr.Loaded(p, out bool bare);
        loadedTile = loaded && !bare;
        if (!loadedTile) return true;
        tr.Read(p, out var cell);
        hasWall = cell.HasWall;
        if (hasWall) TryGetWallObject(server, cell.Wall.tileset, out obj);
        return true;
    }

    public static bool TryReadLoadedWall(World server, int2 p, out bool loadedTile, out bool hasWall, out ObjectID obj)
    {
        loadedTile = false; hasWall = false; obj = ObjectID.None;
        if (server == null || !server.IsCreated) return false;
        return TryReadLoadedWall(new AITileReader(server), server, p, out loadedTile, out hasWall, out obj);
    }

    private static World _hostQueryWorld;
    private static EntityQuery _hostQuery;

    private static EntityQuery HostPlacementQueryOf(World server)
    {
        if (_hostQueryWorld != server || !_hostQueryWorld.IsCreated || !_hostQueryWorld.EntityManager.IsQueryValid(_hostQuery))
        {
            if (_hostQueryWorld != null && _hostQueryWorld != server && _hostQueryWorld.IsCreated && _hostQueryWorld.EntityManager.IsQueryValid(_hostQuery))
                _hostQuery.Dispose();
            _hostQuery = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<PlacementCD>());
            _hostQueryWorld = server;
        }
        return _hostQuery;
    }

    public static void ClearHostPlacementQuery()
    {
        if (_hostQueryWorld != null && _hostQueryWorld.IsCreated && _hostQueryWorld.EntityManager.IsQueryValid(_hostQuery))
            _hostQuery.Dispose();
        _hostQueryWorld = null;
        _hostQuery = default;
    }

    // Reads non-AI PlayerGhost PlacementCD snapshots for host wall placement tracking.
    public static void ReadHostPlacements(World server, List<HostPlacementSnap> outSnaps, int frameSeq)
    {
        outSnaps.Clear();
        if (server == null || !server.IsCreated) return;
        var tr = new AITileReader(server);
        var q = HostPlacementQueryOf(server);
        using (var ents = q.ToEntityArray(Allocator.Temp))
        using (var placements = q.ToComponentDataArray<PlacementCD>(Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                Entity e = ents[i];
                if (AIPlayerSpikeMod.IsAiPlayer(e)) continue;
                var pc = placements[i];
                var aim = new int2(pc.bestPositionToPlaceAt.x, pc.bestPositionToPlaceAt.z);
                TryReadLoadedWall(tr, server, aim, out bool aimLoaded, out bool aimHasWall, out _);
                outSnaps.Add(new HostPlacementSnap
                {
                    PlayerId = ((long)e.Index << 32) | (uint)e.Version,
                    PlacedRunning = pc.timeSincePlaced.isRunning,
                    PlacedTick = pc.timeSincePlaced.startTick.SerializedData,
                    LastX = pc.positionLastPlacedAt.x,
                    LastY = pc.positionLastPlacedAt.z,
                    TileTimerRunning = pc.tilePlacementTimer.isRunning,
                    TileTimerTick = pc.tilePlacementTimer.startTick.SerializedData,
                    PrevIsWall = pc.previouslyPlacedTileType == TileType.wall,
                    AimX = aim.x,
                    AimY = aim.y,
                    AimLoaded = aimLoaded,
                    AimHasWall = aimLoaded && aimHasWall,
                    Frame = frameSeq,
                });
            }
        }
    }

    public static float3 BodyPos(World server, Entity player) => AIBody.Pos(server, player);

    // 2026-11-08 (AIPathBreak): the same game data for another breakable tile type (a big root)
    public static bool TryGetTile(World server, TileType tileType, int tileset, out int health, out int reduction, out ObjectID obj)
        => TryGetTile(server, tileType, tileset, out health, out reduction, out _, out _, out obj);
    public static bool TryGetTile(World server, TileType tileType, int tileset, out int health, out int reduction, out int maxPerHit, out int minPerHit, out ObjectID obj)
    {
        health = 0; reduction = 0; maxPerHit = 0; minPerHit = 0; obj = ObjectID.None;
        var em = server.EntityManager;
        try
        {
            // 칸 읽기 빠른 길: the two singleton queries are kept per world (AIReadQuery), not made and disposed per call
            NativeHashMap<TileTypeTileSetTuple, ObjectDataCD> lookup;
            var lq = AIReadQuery<TileWithTilesetToObjectDataMapCD>.Of(server);
            if (lq.CalculateEntityCount() != 1) return false;
            lookup = lq.GetSingleton<TileWithTilesetToObjectDataMapCD>().lookup;
            BlobAssetReference<PugDatabase.PugDatabaseBank> bank;
            var bq = AIReadQuery<PugDatabase.DatabaseBankCD>.Of(server);
            if (bq.CalculateEntityCount() != 1) return false;
            bank = bq.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            if (!lookup.TryGetValue((tileType, (Tileset)tileset), out ObjectDataCD od)) return false;
            obj = od.objectID;
            Entity prefab = PugDatabase.GetPrimaryPrefabEntity(od.objectID, bank, od.variation);
            if (prefab == Entity.Null || !em.HasComponent<HealthCD>(prefab)) return false;
            health = em.GetComponentData<HealthCD>(prefab).maxHealth;
            if (em.HasComponent<DamageReductionCD>(prefab)) { var dr = em.GetComponentData<DamageReductionCD>(prefab); reduction = dr.reduction; maxPerHit = dr.maxDamagePerHit; minPerHit = dr.minDamagePerHit; }
            return true;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"wall data for tileset {tileset} failed", e);
            return false;
        }
    }

    // Damage estimate for the AI's next hit on a tile: the game's base mining damage (AIMiningData.Bare) + the AI's
    // summarized Mining condition effect (granted e.g. by an equipped pick). Estimate only; the game's
    // CalculateDamage has more terms.
    public static int EstimateMiningDamage(World server, Entity player, out int miningEffect)
    {
        miningEffect = 0;
        try { miningEffect = EntityUtility.GetConditionEffectValue(ConditionEffect.Mining, player, server); } catch { }
        return AIHandCapabilities.Gross(AIMiningData.Bare, 0, miningEffect);
    }

    // Diagnosis while swinging: the AI's player state bits, pending tile-damage entries for p, and entities tagged as
    // damaged tiles near p (with health). Read-only.
    public static string DamageProbe(World server, Entity player, int2 p)
    {
        var em = server.EntityManager;
        string state = "?";
        try
        {
            if (em.HasComponent<PlayerState.PlayerStateCD>(player))
            {
                var s = em.GetComponentData<PlayerState.PlayerStateCD>(player);
                state = $"{s.AllStates()} next={s.nextState} locked={s.isStateLocked}";
            }
        }
        catch { }
        int bufHits = 0, bufDamage = 0, bufEntities = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileDamageBuffer>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                bufEntities++;
                var b = em.GetBuffer<TileDamageBuffer>(e, true);
                for (int i = 0; i < b.Length; i++) if (math.all(b[i].position == p)) { bufHits++; bufDamage += b[i].damage; }
            }
        }
        var tags = new List<string>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileDamageTagCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 pos = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(pos.xz, (float2)p) > 1.5f) continue;
                string hp = em.HasComponent<HealthCD>(e) ? em.GetComponentData<HealthCD>(e).health.ToString() : "-";
                tags.Add($"({pos.x:F1},{pos.z:F1}) hp={hp} on={em.IsComponentEnabled<TileDamageTagCD>(e)}");
            }
        }
        return $"state=[{state}] damageBuffer(target)={bufHits} entries/{bufDamage} dmg (buffers {bufEntities}); damagedTileEntities near=[{string.Join(" ", tags)}]";
    }

    // Health of the live tile entity at p (tile entities exist around players), -1 if none found.
    public static int TileEntityHealth(World server, int2 p) => TileEntityHealth(server, p, TileType.wall);
    // 검수 1 s2: the same read for another tile type (a big root: TileType.bigRoot; -1 when the game keeps no such entity)
    public static int TileEntityHealth(World server, int2 p, TileType type)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                var t = em.GetComponentData<TileCD>(e);
                if (t.tileType != type) continue;
                if (math.all(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position) == p))
                {
                    return em.GetComponentData<HealthCD>(e).health;
                }
            }
        }
        return -1;
    }

    // Reads damaged/live wall tile entity healths in a window in one ECS query (avoids per-tile query overhead).
    public static Dictionary<int2, int> WallEntityHealthsInWindow(World server, int2 center, int radius)
    {
        var map = new Dictionary<int2, int>();
        if (server == null || !server.IsCreated) return map;
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                var t = em.GetComponentData<TileCD>(e);
                if (t.tileType != TileType.wall) continue;
                int2 p = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (math.abs(p.x - center.x) > radius || math.abs(p.y - center.y) > radius) continue;
                map[p] = em.GetComponentData<HealthCD>(e).health;
            }
        }
        return map;
    }
}

// ------------------------------------------------------------------------------------------ farm press cells

// farmflow C4 (2026-11-15, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-design-34.md 3.1; farmflow-c4-impl.md): what a
// farm press's area holds beyond its tiles, for the judge of each press's size (Core AIFarmRange.Judge). Here and not in
// AIFarm.cs (a generation-path file of the scene rule C: its direct ECS reads are counted); AIFarm.ReadRange asks for it
// only on the reads that plan or check a press (extras), not on every before / after read.
// - Decor (DC): GroundDecorationCD entities on the area (PlacementHandlerDigging 96-99: the hoe's cast sees them).
// - DigObject (DO): a diggable object the hoe takes as its tile's target and breaks (149-158: DiggableCD, no TileCD, not
//   destructible, surface priority >= ground's, no RootPlantCD); plants and seeds are the crop read's (PlantCD, GrowingCD).
// - Object (OB): a blocking object (AIObjects.BlockedInView, the frame's cache).
// - Unseen (UK): outside the screen box (AIVision.CanSee).
// - Doors: DoorCD / GateCD entities (the field rule's door tiles, FallbackField).
public static class AIFarmCellRead
{
    public sealed class Extras
    {
        public readonly HashSet<int2> Decor = new HashSet<int2>(), DigObject = new HashSet<int2>(), Object = new HashSet<int2>(), Unseen = new HashSet<int2>();
    }
    private static bool _errLogged;
    // the components whose entity the hoe never takes as an object (AIFarmRange.HoeTakesObject false), left out by the query
    static readonly ComponentType[] DigQueryNone = { ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<PlantCD>(), ComponentType.ReadOnly<GrowingCD>(), ComponentType.ReadOnly<DestructibleObjectCD>(), ComponentType.ReadOnly<RootPlantCD>() };
    static bool In(int2 s, int k, int2 t) => t.x >= s.x && t.x < s.x + k && t.y >= s.y && t.y < s.y + k;
    public static Extras Read(World w, Entity p, int2 s, int k)
    {
        var x = new Extras();
        try
        {
            var em = w.EntityManager;
            float3 me = AIBody.Pos(w, p);
            for (int i = 0; i < k; i++) for (int j = 0; j < k; j++) { var t = s + new int2(i, j); if (!AIVision.CanSee(me, (float2)t)) x.Unseen.Add(t); }
            // farmflow C4 review M-1: the positions in one copy per query (ToComponentDataArray), not one EntityManager read
            // per entity; the diggable query leaves out in the query the kinds the hoe never takes as an object (DigQueryNone,
            // Core AIFarmRange.HoeTakesObject) — tile entities around the player, plants, seeds — so only the area's few
            // entities are looked at one by one (their surface priority)
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<GroundDecorationCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var pos = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                for (int i = 0; i < pos.Length; i++) { var t = AIBody.TileOf(pos[i].Position); if (In(s, k, t)) x.Decor.Add(t); }
            int ground = TileType.ground.GetSurfacePriorityFromJob();
            using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<DiggableCD>(), ComponentType.ReadOnly<LocalTransform>() }, None = DigQueryNone }))
            using (var pos = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < pos.Length && i < ents.Length; i++)
                {
                    var t = AIBody.TileOf(pos[i].Position);
                    if (!In(s, k, t)) continue;
                    var e = ents[i];
                    bool hasSp = em.HasComponent<SurfacePriorityCD>(e);
                    if (AIFarmRange.HoeTakesObject(false, false, false, false, false, hasSp, hasSp ? em.GetComponentData<SurfacePriorityCD>(e).Value : 0, ground)) x.DigObject.Add(t);
                }
            foreach (var t in AIObjects.BlockedInView(w, p, out _)) if (In(s, k, t)) x.Object.Add(t);
        }
        catch (Exception e)
        {
            if (!_errLogged) { _errLogged = true; AIPlayerSpikeMod.LogError("farm: press area extras read failed (logged once; the area reads as unknown)", e); }
            for (int i = 0; i < k; i++) for (int j = 0; j < k; j++) x.Unseen.Add(s + new int2(i, j));
        }
        return x;
    }
    // the blocking objects' tiles in the square (s, k) (the field rule)
    public static HashSet<int2> Objects(World w, Entity p, int2 s, int k)
    {
        var res = new HashSet<int2>();
        try { foreach (var t in AIObjects.BlockedInView(w, p, out _)) if (In(s, k, t)) res.Add(t); }
        catch (Exception e) { if (!_errLogged) { _errLogged = true; AIPlayerSpikeMod.LogError("farm: object read failed (logged once)", e); } }
        return res;
    }
    // door and gate tiles in the square (s, k)
    public static HashSet<int2> Doors(World w, int2 s, int k)
    {
        var res = new HashSet<int2>();
        try
        {
            var em = w.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<DoorCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var pos = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                for (int i = 0; i < pos.Length; i++) { var t = AIBody.TileOf(pos[i].Position); if (In(s, k, t)) res.Add(t); }
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<GateCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var pos = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                for (int i = 0; i < pos.Length; i++) { var t = AIBody.TileOf(pos[i].Position); if (In(s, k, t)) res.Add(t); }
        }
        catch (Exception e)
        {
            if (!_errLogged) { _errLogged = true; AIPlayerSpikeMod.LogError("farm: door read failed (logged once)", e); }
        }
        return res;
    }
}
