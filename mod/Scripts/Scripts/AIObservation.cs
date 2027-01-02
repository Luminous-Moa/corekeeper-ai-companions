// AIObservation — extracted from the existing implementation; behavior and state ownership are unchanged.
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

// ------------------------------------------------------------------------------------------ observation

public class SeenEnemy
{
    public Entity entity;
    public ObjectID id;
    public float3 pos;
    public int health, maxHealth;
    public float dist;
}

public class AIObservation
{
    public float time;
    public float3 pos;
    public int health, maxHealth, hunger;
    public int equippedSlot;
    public ObjectID equipped;
    public float2 half;
    public int walls, walkable, ores;
    public readonly List<(int2 p, int tileset, bool ore, int oreTileset, bool immune)> wallTiles = new List<(int2, int, bool, int, bool)>();
    public readonly List<(int2 p, int tileset)> rootTiles = new List<(int2, int)>();
    public readonly List<(int2 p, TileType type, int tileset, bool immune)> naturalFloorTiles = new List<(int2, TileType, int, bool)>();
    public readonly List<SeenEnemy> enemies = new List<SeenEnemy>();
    // pull: 0 = lying, 1 = being pulled into the AI (the game's auto pickup started; a player sees it fly in), 2 = pulled
    // toward another player
    public readonly List<(ObjectID id, int amount, float3 pos, float dist, int pull)> items = new List<(ObjectID, int, float3, float, int)>();
    public readonly List<Entity> itemEntities = new List<Entity>();
    public float pickupDistance = 1.4f;   // the AI's auto-pickup radius (AutoPickUpItemCD.pickupDistance, base 1.4 tiles)
    public readonly List<(ObjectID id, float3 pos, float dist, bool breakable)> objects = new List<(ObjectID, float3, float, bool)>();   // breakable: health, a reachable damage reduction, not a station (사실 수정 2026-11-09)

    // scene replay S0w (설계 3판 2.3 화면 칸): with grid, the visible tiles' layers as the scan read them (no extra read):
    // per tile its position and the start of its layers in GridLayers (type, tileset pairs). Only the decision
    // preparation's observation asks for it (AIBrain.StepPreparation); nothing else reads it.
    public List<(int2 p, int start, int count)> grid;
    public List<(int type, int set)> gridLayers;
    // S0 final review S3: the grid's lists are kept and used again (the capture gives them back at once: ReleaseGrid),
    // instead of two new lists of 32 KB and more at every recorded observation (less for the GC to collect)
    static List<(int2 p, int start, int count)> _poolGrid;
    static List<(int type, int set)> _poolLayers;

    // 모드성능2 R1 T1 (design-2.md 3-③): this observation as Take(…, withTiles: false) gives it — every field but the tile ones (walls,
    // walkable, ores, wallTiles, rootTiles, the grid), the entity lists copied — so a report that needs both reads the view once
    public AIObservation WithoutTiles()
    {
        var o = new AIObservation { time = time, pos = pos, health = health, maxHealth = maxHealth, hunger = hunger, equippedSlot = equippedSlot, equipped = equipped, half = half, pickupDistance = pickupDistance };
        o.enemies.AddRange(enemies); o.items.AddRange(items); o.itemEntities.AddRange(itemEntities); o.objects.AddRange(objects);
        return o;
    }

    /// <summary>The capture is done with this observation's grid (main thread): its lists go back for the next one.</summary>
    public static void ReleaseGrid(AIObservation o)
    {
        if (o == null || o.grid == null) return;
        o.grid.Clear(); o.gridLayers.Clear();
        _poolGrid = o.grid; _poolLayers = o.gridLayers;
        o.grid = null; o.gridLayers = null;
    }

    // 3-지연.md: timed for the frame profiler (AIFrameProf)
    public static AIObservation Take(World server, Entity player, bool withTiles, bool grid = false)
    {
        using (AIFrameProf.S(withTiles ? "observe.tiles" : "observe"))
        {
            if (!AIFrameProf.AllocDetail || !SeenThisFrame(player)) return TakeImpl(server, player, withTiles, grid);
            using (AIFrameProf.S("observe.again")) return TakeImpl(server, player, withTiles, grid);
        }
    }
    // Only while the sections' bytes are counted: "observe.again" is the character's second and later observation of one frame
    private static readonly Dictionary<Entity, int> _seenFrame = new Dictionary<Entity, int>();
    private static bool SeenThisFrame(Entity player)
    {
        int now = UnityEngine.Time.frameCount;
        bool again = _seenFrame.TryGetValue(player, out int f) && f == now;
        _seenFrame[player] = now;
        return again;
    }
    // How many entries each list of the character's last observation had (walls, roots: of the last one with tiles)
    private struct Counts { public int walls, roots, naturalFloors, enemies, items, objects; }
    private static readonly Dictionary<Entity, Counts> _lastCounts = new Dictionary<Entity, Counts>();
    private static AIObservation TakeImpl(World server, Entity player, bool withTiles, bool grid)
    {
        var em = server.EntityManager;
        var o = new AIObservation();
        _lastCounts.TryGetValue(player, out var last);
        o.enemies.Capacity = AIObjects.Room(last.enemies); o.items.Capacity = AIObjects.Room(last.items); o.itemEntities.Capacity = AIObjects.Room(last.items); o.objects.Capacity = AIObjects.Room(last.objects);
        if (withTiles) { o.wallTiles.Capacity = AIObjects.Room(last.walls); o.rootTiles.Capacity = AIObjects.Room(last.roots); o.naturalFloorTiles.Capacity = AIObjects.Room(last.naturalFloors); }
        if (grid && withTiles)
        {
            o.grid = _poolGrid ?? new List<(int2, int, int)>(1024); o.gridLayers = _poolLayers ?? new List<(int, int)>(2048);
            _poolGrid = null; _poolLayers = null;
        }
        o.time = Time.realtimeSinceStartup;
        o.pos = em.GetComponentData<LocalTransform>(player).Position;
        if (em.HasComponent<HealthCD>(player)) { var h = em.GetComponentData<HealthCD>(player); o.health = h.health; o.maxHealth = AIExperience.MaxHp(em, player, h); }   // 사실 수정 2026-11-09 (재실기 #557 "체력 103/100"): the max with the condition effects (food, potions), as the game shows
        if (em.HasComponent<HungerCD>(player)) o.hunger = em.GetComponentData<HungerCD>(player).hunger;
        if (em.HasComponent<EquippedObjectCD>(player)) { var eq = em.GetComponentData<EquippedObjectCD>(player); o.equippedSlot = eq.equippedSlotIndex; o.equipped = eq.containedObject.objectID; }
        o.half = AIVision.HalfExtents();

        if (withTiles)
        {
            var tr = new AITileReader(server);
            var cellLayers = new List<TileCD>(8);   // 칸 읽기 빠른 길 2: one pass per cell (layers, wall, ore, top), one list per observation
            var view = AIVision.ViewRect(o.pos, o.half);   // the tiles in view: the scene's rectangle (AIWCapture) is the same call
            for (int x = view.X0; x <= view.X1; x++)
            {
                for (int z = view.Y0; z <= view.Y1; z++)
                {
                    var p = new int2(x, z);
                    int gs = o.gridLayers?.Count ?? 0;
                    cellLayers.Clear();
                    tr.Read(p, out var cell, cellLayers);
                    foreach (var layer in cellLayers)
                    {
                        if (layer.tileType == TileType.bigRoot) o.rootTiles.Add((p, layer.tileset));
                        o.gridLayers?.Add(((int)layer.tileType, layer.tileset));
                    }
                    o.grid?.Add((p, gs, o.gridLayers.Count - gs));
                    if (cell.HasWall)
                    {
                        o.walls++;
                        if (cell.HasOre) o.ores++;
                        o.wallTiles.Add((p, cell.Wall.tileset, cell.HasOre, cell.OreTileset, cell.HasImmune));
                    }
                    else if (cell.Walkable) o.walkable++;
                    if (cell.Top.tileType == TileType.groundSlime || cell.Top.tileType == TileType.chrysalis)
                        o.naturalFloorTiles.Add((p, cell.Top.tileType, cell.Top.tileset, cell.HasImmune));
                }
            }
        }

        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(o.pos, p.xz)) continue;
                var h = em.GetComponentData<HealthCD>(e);
                if (h.health <= 0) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (!AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                o.enemies.Add(new SeenEnemy
                {
                    entity = e,
                    id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None,
                    pos = p, health = h.health, maxHealth = h.maxHealth, dist = math.distance(p.xz, o.pos.xz),
                });
            }
        }
        o.enemies.Sort((a, b) => a.dist.CompareTo(b.dist));

        var itemRows = new List<((ObjectID id, int amount, float3 pos, float dist, int pull) item, Entity entity)>(AIObjects.Room(last.items));
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(o.pos, p.xz)) continue;
                var b = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                if (b.Length == 0 || b[0].objectID == ObjectID.None) continue;
                var pu = em.GetComponentData<PickUpItemCD>(e);
                if (pu.state == PickUpItemState.HasBeenPickedUp) continue;   // already taken (vanishing into a bag)
                int pull = pu.state == PickUpItemState.IsBeingPickedUp || pu.state == PickUpItemState.ForcePickUp ? (pu.targetEntity == player ? 1 : 2) : 0;
                itemRows.Add(((b[0].objectID, b[0].amount, p, math.distance(p.xz, o.pos.xz), pull), e));
            }
        }
        itemRows.Sort((a, b) => a.item.dist.CompareTo(b.item.dist));
        for (int i = 0; i < itemRows.Count; i++)
        {
            o.items.Add(itemRows[i].item);
            o.itemEntities.Add(itemRows[i].entity);
        }
        if (em.HasComponent<AutoPickUpItemCD>(player)) o.pickupDistance = em.GetComponentData<AutoPickUpItemCD>(player).pickupDistance;

        // Placed/natural objects with a physics collider (things a player bumps into), excluding players, enemies,
        // dropped items and tiles.
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<PhysicsCollider>(),
            ComponentType.Exclude<PlayerGhost>(), ComponentType.Exclude<EnemyCD>(), ComponentType.Exclude<PickUpItemCD>(), ComponentType.Exclude<TileCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(o.pos, p.xz)) continue;
                bool breakable = em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health > 0 && !em.HasBuffer<CanCraftObjectsBuffer>(e)
                    && !(em.HasComponent<DamageReductionCD>(e) && AIPathBreak.Unbreakable(em.GetComponentData<DamageReductionCD>(e).reduction));
                o.objects.Add((em.GetComponentData<ObjectDataCD>(e).objectID, p, math.distance(p.xz, o.pos.xz), breakable));
            }
        }
        o.objects.Sort((a, b) => a.dist.CompareTo(b.dist));
        if (withTiles) { last.walls = o.wallTiles.Count; last.roots = o.rootTiles.Count; last.naturalFloors = o.naturalFloorTiles.Count; }
        last.enemies = o.enemies.Count; last.items = o.items.Count; last.objects = o.objects.Count;
        _lastCounts[player] = last;
        return o;
    }

    private struct NearEnemy { public ObjectID id; public float dist; public int health; }

    // Lightweight top-3 visible hostile enemy summary for AIVitals 0.5 s sampling (avoids item/object queries and observation lists).
    internal static string NearestEnemiesText(World server, Entity player, float3 pos)
    {
        var em = server.EntityManager;
        AIVision.HalfExtents();
        NearEnemy e0 = default, e1 = default, e2 = default;
        int n = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(pos, p.xz)) continue;
                var h = em.GetComponentData<HealthCD>(e);
                if (h.health <= 0) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (!AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                var cur = new NearEnemy
                {
                    id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None,
                    dist = math.distance(p.xz, pos.xz),
                    health = h.health,
                };
                if (n == 0) { e0 = cur; n = 1; }
                else if (n == 1) { if (cur.dist < e0.dist) { e1 = e0; e0 = cur; } else e1 = cur; n = 2; }
                else if (n < 3 || cur.dist < e2.dist)
                {
                    if (cur.dist < e0.dist) { e2 = e1; e1 = e0; e0 = cur; }
                    else if (cur.dist < e1.dist) { e2 = e1; e1 = cur; }
                    else e2 = cur;
                    if (n < 3) n = 3;
                }
            }
        }
        if (n == 0) return "";
        var sb = new StringBuilder(n * 24);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(", ");
            var x = i == 0 ? e0 : i == 1 ? e1 : e2;
            sb.Append(x.id).Append(' ').Append(x.dist.ToString("F1")).Append(" hp").Append(x.health);
        }
        return sb.ToString();
    }
}
