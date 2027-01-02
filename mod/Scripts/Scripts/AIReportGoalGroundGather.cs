using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using TileFact = AIReportGoalGround.Tile;

internal static class AIReportGoalGroundGather
{
    internal readonly struct Prepared
    {
        public readonly AIReportGoalGround.Spec Target;
        public readonly HashSet<int> Hoeable;
        public readonly string Seed;
        public readonly HashSet<string> Grounds;
        public readonly HashSet<int2> Plan, Field;
        public readonly IReadOnlyDictionary<int2, AIFarm.Crop> Crops;

        internal Prepared(AIReportGoalGround.Spec target, List<int> hoeable, string seed, List<string> grounds, AIFarm.Snap farm)
        {
            Target = target;
            Crops = farm?.crops;
            Hoeable = hoeable.Count == 0 ? null : new HashSet<int>(hoeable);
            Grounds = grounds == null || grounds.Count == 0 ? null : new HashSet<string>(grounds, StringComparer.Ordinal);
            Seed = Grounds == null ? null : seed;
            Plan = null;
            Field = null;
            if (farm?.planNow != null)
            {
                Plan = new HashSet<int2>();
                foreach (var t in farm.planNow.Tiles) Plan.Add(new int2(t.x, t.y));
            }
            else if (farm?.field != null) Field = new HashSet<int2>(farm.field);
        }
    }

    // Only preparation can load farm data or look up a slot in the base plan.
    internal static Prepared Prepare(World server, Entity player, ReportFacts f)
    {
        var cg = AIBrain.Goal;
        if (cg == null || !cg.IsReal) return default;
        string verb = AIGoalKinds.Of(cg.kind)?.WireName;
        var spec = AIReportGoalGround.TryResolveSpec(verb, cg.where, AIBasePlanPlace.Slot);
        if (spec == null) return default;
        List<string> grounds = null;
        if (AIReportGoalGround.CheckSeed(verb, cg.mode, () => cg.item != ObjectID.None && AIFarm.IsSeed(server, cg.item)))
            grounds = AIBasePlan.SeedGrounds(server, player, cg.item);
        return new Prepared(spec, AIFarm.HoeableTilesets(server, player), cg.item.ToString(), grounds, f.Farm);
    }

    internal static GoalGroundFacts Capture(World server, Entity player, ReportFacts f, Prepared input)
    {
        if (input.Target == null) return null;
        var view = AIViewRect.Of(f.O.pos.xz, f.O.half);
        var visible = AIReportGoalGround.CollectVisibleTargetTiles(input.Target, view.X0, view.Y0, view.X1, view.Y1,
            out long total, out long outside);
        var targets = new Dictionary<(int, int), TileFact>();
        string verb = input.Target.Verb;
        if (visible.Count == 0) return AIReportGoalGround.Summarize(total, outside, targets.Values, verb, input.Seed);
        var em = server.EntityManager;
        var tr = new AITileReader(em);
        if (!tr.Ok) return AIReportGoalGround.Summarize(total, outside, targets.Values, verb, input.Seed);

        AIWallData.TileMap map = default;
        using (var mapQ = em.CreateEntityQuery(ComponentType.ReadOnly<TileWithTilesetToObjectDataMapCD>()))
            if (mapQ.CalculateEntityCount() == 1)
                map = new AIWallData.TileMap(mapQ.GetSingleton<TileWithTilesetToObjectDataMapCD>());

        var layers = new List<TileCD>();
        foreach (var t in visible)
        {
            var p = new int2(t.x, t.y);
            if (!AIVision.CanSee(f.O.pos, new float2(t.x, t.y), f.O.half)) { outside++; continue; }
            bool loaded = tr.Loaded(p, out bool bare) && !bare;
            if (!loaded) continue;
            layers.Clear();
            tr.Read(p, out var cell, layers);
            var tile = new TileFact
            {
                Dug = cell.HasDug, Wet = cell.HasWatered, Root = cell.HasRoot, Fence = cell.HasFence,
                Bridge = cell.HasBridge, Ore = cell.HasOre,
                Immune = cell.HasImmune,
                Pad = verb == "place" && p.x >= -1 && p.x <= 1 && p.y >= -1 && p.y <= 1,
            };
            if (input.Crops != null && input.Crops.TryGetValue(p, out var crop))
            {
                tile.Crop = crop.id.ToString();
                tile.Ripe = crop.ripe;
            }
            if (cell.HasWall)
                tile.Wall = AIWallData.TryGetWallObject(server, cell.Wall.tileset, out ObjectID wid, map)
                    ? $"{wid}" : ((Tileset)cell.Wall.tileset).ToString();
            int ts = -1;
            foreach (var layer in layers)
            {
                if (layer.tileType == TileType.water)
                {
                    if (layer.tileset == (int)Tileset.Lava) tile.Lava = true;
                    else tile.Water = true;
                }
                if (layer.tileType == TileType.pit) tile.Pit = true;
                if (layer.tileType == TileType.ground ||
                    (ts < 0 && (layer.tileType == TileType.dugUpGround || layer.tileType == TileType.wateredGround)))
                    ts = layer.tileset;
            }
            if (ts >= 0)
            {
                var lookup = map.Data.lookup;
                tile.Ground = lookup.IsCreated && lookup.TryGetValue((TileType.ground, (Tileset)ts), out ObjectDataCD gd)
                    && gd.objectID != ObjectID.None ? gd.objectID.ToString() : ((Tileset)ts).ToString();
            }
            if ((cell.Top.tileType == TileType.groundSlime || cell.Top.tileType == TileType.chrysalis)
                && map.Data.lookup.IsCreated
                && map.Data.lookup.TryGetValue((cell.Top.tileType, (Tileset)cell.Top.tileset), out ObjectDataCD cd)
                && cd.objectID != ObjectID.None)
                tile.Cover = cd.objectID.ToString();
            if (ts >= 0 && input.Hoeable != null) tile.Hoeable = input.Hoeable.Contains(ts);
            if (input.Grounds != null) tile.Fits = ts >= 0 && input.Grounds.Contains(((Tileset)ts).ToString());
            if (input.Plan != null) tile.InPlan = input.Plan.Contains(p);
            tile.Field = input.Field != null && input.Field.Contains(p);
            targets.Add(t, tile);
        }

        if (targets.Count > 0)
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) ||
                    em.HasComponent<PickUpItemCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<CritterCD>(e) ||
                    em.HasComponent<GrowingCD>(e) || em.HasComponent<PlantCD>(e) ||
                    (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) ||
                    (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                if (od.objectID == ObjectID.None) continue;
                ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation);
                if (info == null) continue;
                var size = new int2(info.prefabTileSize.x, info.prefabTileSize.y);
                var offset = new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y);
                if (em.HasComponent<DirectionCD>(e))
                    em.GetComponentData<DirectionCD>(e).GetPrefabOffsetAndTileSize(offset, size, out offset, out size);
                var origin = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                foreach (var point in AIReportGoalGround.Footprint(origin.x, origin.y, offset.x, offset.y,
                    size.x, size.y))
                    if (targets.TryGetValue(point, out var hit)) hit.Objects.Add($"{od.objectID}");
            }
        }
        return AIReportGoalGround.Summarize(total, outside, targets.Values, verb, input.Seed);
    }
}
