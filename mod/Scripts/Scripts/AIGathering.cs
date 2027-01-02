using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public sealed class AIGatherTarget
{
    public readonly string Kind, Key, Family;
    public readonly int2 Tile;
    public readonly Entity Entity;
    public readonly ObjectID Item;
    public readonly int Variation, Tileset, OreTileset;
    public readonly int MaxYield; // -1: a native action's maximum result is unknown, not an assumed reward
    public readonly bool Ore, Progress;
    public AIGatherTarget(string kind, string key, string family, int2 tile, Entity entity,
        ObjectID item, int variation, int tileset, bool ore, int oreTileset, bool progress, int maxYield = -1)
    { Kind = kind; Key = key; Family = family; Tile = tile; Entity = entity;
      Item = item; Variation = variation; Tileset = tileset; Ore = ore; OreTileset = oreTileset; Progress = progress; MaxYield = maxYield; }
}

// Read-only snapshot: callers receive a copy rather than the mutable array that execution owns.
public sealed class AIGatherSelection
{
    private readonly AIGatherTarget[] _targets;
    public readonly string Key;
    public readonly Entity Player;
    public AIGatherSelection(Entity player, string key, IEnumerable<AIGatherTarget> targets)
    { Player = player; Key = key; _targets = new List<AIGatherTarget>(targets).ToArray(); }
    public AIGatherTarget[] Targets => (AIGatherTarget[])_targets.Clone();
    public int Count => _targets.Length;
}

public static class AIGathering
{
    // The item a single gather choice gives (wall item or its ore, Wood for a big root, else the choice's own item).
    public static ObjectID ProductOf(World server, AICandidate candidate)
    {
        var tr = new AITileReader(server);
        if ((candidate.kind == "mine" || candidate.kind == "edgemat") && tr.HasWall(candidate.tile, out var wall, out bool ore, out int oreTileset)
            && AIWallData.TryGet(server, wall.tileset, out _, out _, out ObjectID wallItem))
            return ore && AIBrain.TryOreObject(server, oreTileset, out ObjectID oreItem) ? oreItem : wallItem;
        if (candidate.kind == "root") return ObjectID.Wood;
        return candidate.itemId;
    }
    // N13 (2026-11-09 재실기 #1, #588): the item that names a gather choice in the field facts — its item when set, else the
    // object a break targets (AddCandidates names a visible break the same way; one outside its sight check stayed None),
    // else the product of a wall / root.
    public static ObjectID ObservedItem(World server, AICandidate candidate)
    {
        if (candidate.itemId != ObjectID.None) return candidate.itemId;
        var em = server.EntityManager;
        if (candidate.kind == "break" && candidate.entity != Entity.Null && em.Exists(candidate.entity) && em.HasComponent<ObjectDataCD>(candidate.entity))
            return em.GetComponentData<ObjectDataCD>(candidate.entity).objectID;
        return ProductOf(server, candidate);
    }
    public static void AddCandidates(World server, Entity player, AIObservation observation, List<AICandidate> candidates)
    {
        using var section = AIFrameProf.S("cand.compose.gather");   // 모드성능2 R0
        var targets = new List<AIGatherTarget>(); var keys = new HashSet<string>();
        var em = server.EntityManager; var tr = new AITileReader(server);
        // Item observation has no entity identity. Capture it here so a delayed answer never selects a replacement.
        var drops = new List<AIGatherTarget>();
        if (candidates.Exists(c => c.kind == "pickup"))
        {
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var entities = query.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                {
                    var pos = em.GetComponentData<LocalTransform>(entity).Position;
                    if (!AIVision.CanSee(observation.pos, pos.xz)) continue;
                    var data = em.GetBuffer<ContainedObjectsBuffer>(entity, true);
                    if (data.Length == 0 || data[0].objectID == ObjectID.None) continue;
                    var pick = em.GetComponentData<PickUpItemCD>(entity);
                    if (pick.state == PickUpItemState.HasBeenPickedUp) continue;
                    var tile = AIBody.TileOf(pos);
                    drops.Add(new AIGatherTarget("pickup", "drop:" + entity.Index + ":" + entity.Version,
                        "pickup:" + data[0].objectID + ":" + data[0].variation, tile, entity,
                        data[0].objectID, data[0].variation, 0, false, 0, false, data[0].amount));
                }
        }
        var memberOf = new Dictionary<string, AICandidate>();   // review 막음-2: target key -> the direct choice it came from
        foreach (var candidate in candidates)
        {
            if (!AIVision.CanSee(observation.pos, candidate.tile)) continue;
            AIGatherTarget target = null;
            if (candidate.kind == "mine" && tr.HasWall(candidate.tile, out var wall, out bool ore, out int oreTileset)
                && AIWallData.TryGet(server, wall.tileset, out _, out _, out ObjectID wallItem))
            {
                ObjectID product = wallItem;
                if (ore && AIBrain.TryOreObject(server, oreTileset, out ObjectID oreItem)) product = oreItem;
                target = new AIGatherTarget("mine", candidate.key, "mine:" + wall.tileset + ":" + ore + ":" + oreTileset,
                    candidate.tile, Entity.Null, product, 0, wall.tileset, ore, oreTileset, candidate.progress);
            }
            else if (candidate.kind == "root" && !AIEdge.IsProtectedRoot(candidate.tile))
            {
                foreach (var layer in tr.Layers(candidate.tile)) if (layer.tileType == TileType.bigRoot)
                { target = new AIGatherTarget("root", candidate.key, "root:" + layer.tileset, candidate.tile,
                    Entity.Null, ObjectID.Wood, 0, layer.tileset, false, 0, candidate.progress); break; }
            }
            else if (candidate.kind == "break" && em.Exists(candidate.entity) && em.HasComponent<ObjectDataCD>(candidate.entity) && !em.HasComponent<PlayerGraveCD>(candidate.entity))
            {
                var data = em.GetComponentData<ObjectDataCD>(candidate.entity);
                target = new AIGatherTarget("break", candidate.key + ":" + candidate.entity.Version,
                    "break:" + data.objectID + ":" + data.variation, candidate.tile, candidate.entity,
                    data.objectID, data.variation, 0, false, 0, candidate.progress);
            }
            else if (candidate.kind == "pickup")
            {
                foreach (var drop in drops)
                    if (math.all(drop.Tile == candidate.tile) && (candidate.itemId == ObjectID.None || candidate.itemId == drop.Item) && keys.Add(drop.Key))
                        targets.Add(new AIGatherTarget(drop.Kind, drop.Key, drop.Family, drop.Tile, drop.Entity,
                            drop.Item, drop.Variation, 0, false, 0, candidate.progress, drop.MaxYield));
            }
            else if (candidate.kind == "hoe_tile" && !candidate.toolShort)
            {
                target = new AIGatherTarget("hoe_tile", candidate.key, $"hoe_tile:{candidate.tileType}:{candidate.tileset}",
                    candidate.tile, Entity.Null, candidate.itemId, 0, candidate.tileset, false, candidate.tileType, candidate.progress, maxYield: 1);
            }
            if (target != null)
            {
                candidate.itemId = target.Item;
                if (keys.Add(target.Key)) targets.Add(target);
                memberOf[target.Key] = candidate;
            }
        }
        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < candidates.Count; i++)
            if (candidates[i].key != null) existingKeys.Add(candidates[i].key);
        foreach (var group in AIGatheringRules.Components(targets, t => t.Family, t => t.Tile.x, t => t.Tile.y))
        {
            if (group.Count < 2) continue; // a single observed target already has its direct choice
            group.Sort((a, b) => math.distance(observation.pos.xz, (float2)a.Tile).CompareTo(math.distance(observation.pos.xz, (float2)b.Tile)));
            var identities = new List<string>(); bool progress = false;
            foreach (var target in group) { identities.Add(target.Key); progress |= target.Progress; }
            identities.Sort(StringComparer.Ordinal);
            string key = "gather:" + string.Join("|", identities);
            if (!existingKeys.Add(key)) continue;
            var selection = new AIGatherSelection(player, key, group);
            var resources = group.ConvertAll(t => t.Item + "@" + t.Tile.x + "," + t.Tile.y).ToArray();
            // review 막음-2: a group yields what its members yield (a break member's own id is not its product)
            List<ObjectID> groupGives = null; bool groupHunger = false, groupExplosive = false;
            foreach (var target in group)
                if (memberOf.TryGetValue(target.Key, out var m))
                {
                    groupHunger |= m.hungerFood;
                    groupExplosive |= m.explosiveWall;
                    if (m.gives != null) foreach (var gv in m.gives) { if (groupGives == null) groupGives = new List<ObjectID>(); if (!groupGives.Contains(gv)) groupGives.Add(gv); }
                }
            candidates.Add(new AICandidate { kind = "gather_group", key = key, gather = selection, tile = group[0].Tile, resources = resources,
                itemId = group[0].Item, progress = progress, targetLabel = "보이는 채집 묶음", gives = groupGives, hungerFood = groupHunger, explosiveWall = groupExplosive });
        }
    }

    public static AISkill Make(AICandidate candidate) => candidate.gather == null ? null : new AIGatherSkill(candidate.gather);
    public static string LimitNote(World server, Entity player)
    {
        var notes = new List<string>();
        foreach (var limit in AIExpedition.ActiveLimits()) notes.Add($"원부탁#{limit.OrderId} 명시 확보 상한 {limit.Item} {limit.Maximum}개, 실제 누적 {limit.Acquired}");
        return notes.Count == 0 ? "" : string.Join("; ", notes) + ". 단순 목표와 별개이며 귀환·정리·정비에도 원부탁 조건 유지. 최대 산출량 미확인·불가분 물품 초과 가능 시 다음 채집을 보류하고 작은 대상/다른 행동/상위 재계획 선택. 주변 자동줍기까지 절대 수량 보장은 아님.";
    }
    public static string LimitReason(World server, Entity player, AICandidate candidate)
    {
        if (candidate == null || !HasExplicitLimit) return null;
        if (candidate.kind == "mine" || candidate.kind == "edgemat")
            return WallLimit(server, player, candidate.tile, candidate.kind);
        if (candidate.kind == "root") return RootLimit(server, player, candidate.tile, candidate.kind);
        if (candidate.kind == "break") return ObjectLimit(server, player, candidate.entity, candidate.kind);
        if (candidate.kind == "hoe_tile")
        {
            foreach (var limit in AIExpedition.ActiveLimits())
                if (string.Equals(limit.Item, candidate.itemId.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    string reason = AIGatheringRules.LimitReason(limit.Maximum, limit.Acquired, 1);
                    if (reason != null) return $"원부탁#{limit.OrderId} {limit.Item}: " + reason;
                }
            return null;
        }
        if (candidate.kind == "farm" && candidate.actionMode == "harvest") return HarvestCandidateLimit(server, player, candidate);
        if (candidate.kind == "dig")
        {
            var plan = AITunnel.Plan(server, player, candidate.tile, out string why);
            if (plan == null) return UnknownDestructionFact(server, player, "dig 경로 " + candidate.tile + ": " + why, "dig 경로 int2(#, #): " + (string.IsNullOrEmpty(AITunnel.LastReasonShape) ? why : AITunnel.LastReasonShape), null).Text;
            foreach (var wall in plan.walls)
            {
                string limited = WallLimit(server, player, wall.p, "dig 경로 벽");
                if (limited != null) return limited;
            }
            return null; // a reobserved route with no destructive action is an ordinary walk
        }
        if (candidate.gather != null)
        {
            var runtime = new AIGatherRuntime();
            foreach (var target in candidate.gather.Targets)
                if (runtime.Check(server, player, target) == null)
                    return LimitTarget(server, player, target);
            return null;
        }
        if (candidate.kind != "pickup" && candidate.kind != "edgepickup") return null;
        int upper = -1;
        if (candidate.kind == "pickup")
        {
            // The source candidate may be old. Sum current observed same-item stacks at its exact selected tile.
            long count = 0;
            var observation = AIObservation.Take(server, player, false);
            foreach (var item in observation.items)
                if (item.id == candidate.itemId && math.all(AIBody.TileOf(item.pos) == candidate.tile)) count += item.amount;
            if (count > 0 && count <= int.MaxValue) upper = (int)count;
        }
        foreach (var limit in AIExpedition.ActiveLimits())
            if (string.Equals(limit.Item, candidate.itemId.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                string reason = AIGatheringRules.LimitReason(limit.Maximum, limit.Acquired, upper);
                if (reason != null) return $"원부탁#{limit.OrderId} {limit.Item}: " + reason;
            }
        return null;
    }
    internal static string LimitTarget(World server, Entity player, AIGatherTarget target, Func<ExpeditionLimit, long> acquired = null)
    {
        if (!HasExplicitLimit) return null;
        if (target.Kind == "mine") return WallLimit(server, player, target.Tile, "선택 묶음 mine");
        if (target.Kind == "root") return RootLimit(server, player, target.Tile, "선택 묶음 root");
        if (target.Kind == "break") return ObjectLimit(server, player, target.Entity, "선택 묶음 break");
        foreach (var limit in AIExpedition.ActiveLimits())
            if (string.Equals(limit.Item, target.Item.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                string reason = AIGatheringRules.LimitReason(limit.Maximum, acquired == null ? limit.Acquired : acquired(limit), target.Kind == "pickup" ? target.MaxYield : target.Kind == "hoe_tile" ? 1 : -1);
                if (reason != null) return $"원부탁#{limit.OrderId} {limit.Item}: " + reason;
            }
        return null;
    }
    // Runtime destruction gates inspect the real source. Candidate progress/item metadata is never a drop contract.
    public static string WallLimit(World server, Entity player, int2 tile, string action) => WallLimitFact(server, player, tile, action)?.Text;
    public static FailureReasonFact? WallLimitFact(World server, Entity player, int2 tile, string action)
    {
        if (!HasExplicitLimit) return null;
        string tt = $"({tile.x},{tile.y})";
        if (!AIVision.CanSee(AIBody.Pos(server, player), tile)) return UnknownDestructionFact(server, player, $"{action} ({tile.x},{tile.y})가 현재 보이지 않아 파괴 원본을 재검증하지 못함", $"{action} (#,#)가 현재 보이지 않아 파괴 원본을 재검증하지 못함", tt);
        if (!new AITileReader(server).HasWall(tile, out var wall, out bool ore, out int oreTileset)) return null;
        ObjectID source = ObjectID.None, oreItem = ObjectID.None;
        AIWallData.TryGet(server, wall.tileset, out _, out _, out source);
        bool knownOre = ore && AIBrain.TryOreObject(server, oreTileset, out oreItem);
        string oreName = knownOre ? oreItem.ToString() : "미확정";
        return UnknownDestructionFact(server, player,
            $"{action} 실제 벽 ({tile.x},{tile.y}) tileset={wall.tileset} 원본={source}, ore={ore}, 광석={oreName}",
            $"{action} 실제 벽 (#,#) tileset=# 원본={source}, ore={ore}, 광석={oreName}", tt);
    }
    public static string RootLimit(World server, Entity player, int2 tile, string action) => RootLimitFact(server, player, tile, action)?.Text;
    public static FailureReasonFact? RootLimitFact(World server, Entity player, int2 tile, string action)
    {
        if (!HasExplicitLimit) return null;
        string tt = $"({tile.x},{tile.y})";
        if (!AIVision.CanSee(AIBody.Pos(server, player), tile)) return UnknownDestructionFact(server, player, $"{action} ({tile.x},{tile.y})가 현재 보이지 않아 뿌리를 재검증하지 못함", $"{action} (#,#)가 현재 보이지 않아 뿌리를 재검증하지 못함", tt);
        foreach (var layer in new AITileReader(server).Layers(tile))
            if (layer.tileType == TileType.bigRoot) return UnknownDestructionFact(server, player, $"{action} 실제 뿌리 ({tile.x},{tile.y}) tileset={layer.tileset}", $"{action} 실제 뿌리 (#,#) tileset=#", tt);
        return null;
    }
    public static string ObjectLimit(World server, Entity player, Entity entity, string action) => ObjectLimitFact(server, player, entity, action)?.Text;
    public static FailureReasonFact? ObjectLimitFact(World server, Entity player, Entity entity, string action)
    {
        if (!HasExplicitLimit) return null;
        var em = server.EntityManager;
        if (!em.Exists(entity) || em.HasComponent<Disabled>(entity)
            || em.HasComponent<EntityDestroyedCD>(entity) && em.IsComponentEnabled<EntityDestroyedCD>(entity)
            || !em.HasComponent<HealthCD>(entity) || em.GetComponentData<HealthCD>(entity).health <= 0) return null;
        if (!em.HasComponent<LocalTransform>(entity) || !AIVision.CanSee(AIBody.Pos(server, player), em.GetComponentData<LocalTransform>(entity).Position.xz))
            return UnknownDestructionFact(server, player, $"{action} 선택 물체 entity={entity.Index}:{entity.Version}가 현재 보이지 않아 원본을 재검증하지 못함", $"{action} 선택 물체 entity=#:#가 현재 보이지 않아 원본을 재검증하지 못함", null);
        string source = em.HasComponent<ObjectDataCD>(entity) ? em.GetComponentData<ObjectDataCD>(entity).objectID.ToString() : "미확정";
        bool hasPos = em.HasComponent<LocalTransform>(entity);
        string at = hasPos ? AIBody.TileOf(em.GetComponentData<LocalTransform>(entity).Position).ToString() : "위치 미확정";
        string atShape = hasPos ? "int2(#, #)" : "위치 미확정";
        string rt = null;
        if (hasPos) { var pt = AIBody.TileOf(em.GetComponentData<LocalTransform>(entity).Position); rt = $"({pt.x}, {pt.y})"; }
        return UnknownDestructionFact(server, player,
            $"{action} 실제 물체 entity={entity.Index}:{entity.Version}, 원본={source}, 위치={at}",
            $"{action} 실제 물체 entity=#:#, 원본={source}, 위치={atShape}", rt);
    }
    public static string HarvestCandidateLimit(World server, Entity player, AICandidate candidate)
    {
        if (!HasExplicitLimit || candidate.kind != "farm" || candidate.actionMode != "harvest") return null;
        foreach (var tile in candidate.tiles ?? new List<int2> { candidate.tile })
        {
            string limit = HarvestLimit(server, player, tile, "farm harvest 후보");
            if (limit != null) return limit;
        }
        return null;
    }
    public static string HarvestLimit(World server, Entity player, int2 tile, string action) => HarvestLimitFact(server, player, tile, action)?.Text;
    public static FailureReasonFact? HarvestLimitFact(World server, Entity player, int2 tile, string action)
    {
        if (!HasExplicitLimit) return null;
        string tt = $"({tile.x},{tile.y})";
        if (!AIVision.CanSee(AIBody.Pos(server, player), tile)) return UnknownDestructionFact(server, player, $"{action} ({tile.x},{tile.y})가 현재 보이지 않아 작물을 재검증하지 못함", $"{action} (#,#)가 현재 보이지 않아 작물을 재검증하지 못함", tt);
        if (!AIFarm.CropsInView(server, AIBody.Pos(server, player)).TryGetValue(tile, out var crop) || !crop.ripe) return null;
        return UnknownDestructionFact(server, player,
            $"{action} 실제 익은 작물 ({tile.x},{tile.y}) entity={crop.e.Index}:{crop.e.Version}, 원본={crop.id}, PlantCD 기본 산출={crop.harvest}x{crop.n}(보너스 포함 최대량 아님)",
            $"{action} 실제 익은 작물 (#,#) entity=#:#, 원본={crop.id}, PlantCD 기본 산출={crop.harvest}x#(보너스 포함 최대량 아님)", tt);
    }
    private static bool HasExplicitLimit => AIExpedition.HasActiveLimits();
    private static FailureReasonFact UnknownDestructionFact(World server, Entity player, string source, string sourceShape, string target)
    {
        var reasons = new List<string>();
        var shapes = new List<string>();
        foreach (var limit in AIExpedition.ActiveLimits())
        {
            reasons.Add($"원부탁#{limit.OrderId} {limit.Item}: " + AIGatheringRules.LimitReason(limit.Maximum, limit.Acquired, -1));
            shapes.Add($"원부탁## {limit.Item}: " + AIGatheringRules.LimitReasonShape(limit.Maximum, limit.Acquired, -1));
        }
        return FailureReasonFact.Fixed(
            source + ". 조건 품목 이외 품목만 산출된다고 확정할 근거가 없고 최대 산출량도 미확정. " + string.Join("; ", reasons),
            sourceShape + ". 조건 품목 이외 품목만 산출된다고 확정할 근거가 없고 최대 산출량도 미확정. " + string.Join("; ", shapes),
            reasonTarget: target);
    }
    public static string Stale(World server, Entity player, AICandidate candidate)
    {
        var selection = candidate.gather;
        if (selection == null || selection.Player != player) return "채집 묶음의 대상 또는 캐릭터가 바뀜";
        var runtime = new AIGatherRuntime();
        foreach (var target in selection.Targets) if (runtime.Check(server, player, target) == null) return null;
        return "선택 당시 채집 대상이 모두 사라졌거나 현재 실행할 수 없음";
    }
}

// A world boundary allows offline verification of the actual production sequence, including interruption and recovery.
public interface IAIGatherRuntime
{
    string Check(World server, Entity player, AIGatherTarget target);
    AISkill Begin(AIGatherTarget target);
    AISkill Recovery(World server, Entity player, AIGatherTarget target);
    Dictionary<ObjectID, int> Counts(World server, Entity player);
    float3 Position(World server, Entity player);
    bool DropLeft(World server, Entity player, AIGatherTarget target);   // rootfast: a drop near the target that is not already flying into this bag
    bool MayJoin(World server, Entity player, AIGatherTarget target);   // rootfast: a root that came into view may join the group
    bool RootGoal(World server, Entity player, out long count, out long progress, out long flying);   // rootfast 목표 넘침: the measured wood step (count, progress) and the wood flying in
}

public sealed class AIGatherRuntime : IAIGatherRuntime
{
    public string Check(World server, Entity player, AIGatherTarget target)
    {
        if (!AIVision.CanSee(AIBody.Pos(server, player), target.Tile)) return "선택한 대상이 현재 시야 밖임";
        if ((target.Kind == "mine" || target.Kind == "root") && AIBrain.GatherMoreOnActive && !AIBrain.GatherMoreHasWorkingPick(server, player, wall: target.Kind == "mine"))
            return "이어 캐기 중 사용할 곡괭이가 없어 채집 중단";
        if (target.Kind == "hoe_tile" && AIBrain.GatherMoreOnActive && !AIHoeFloor.HasWorkingHoe(server, player))
            return "이어 캐기 중 사용할 괭이가 없어 채집 중단";
        var em = server.EntityManager; var tr = new AITileReader(server);
        if (target.Kind == "mine")
        {
            if (!tr.HasWall(target.Tile, out var wall, out bool ore, out int oreTileset)) return "선택한 벽이 이미 없음";
            if (AIWallData.TryGet(server, wall.tileset, out _, out _, out ObjectID wobj) && AIWayLayer.PlacedWallCloser(server, player)(target.Tile, wobj))
                return "기지 안 놓인 벽이라 채집 제외";
            if (AIEdge.IsProtectedGatherWall(target.Tile)) return "공용 기지·기지 범위 벽이라 채집 제외";
            return wall.tileset != target.Tileset || ore != target.Ore || oreTileset != target.OreTileset ? "선택한 벽/광석 종류가 바뀜" : null;
        }
        if (target.Kind == "root")
        {
            if (AIEdge.IsProtectedRoot(target.Tile)) return "공용 기지 둘레·문 옆 큰 뿌리라 채집 제외";
            foreach (var layer in tr.Layers(target.Tile)) if (layer.tileType == TileType.bigRoot && layer.tileset == target.Tileset) return null;
            return "선택한 뿌리가 이미 없거나 종류가 바뀜";
        }
        if (target.Kind == "hoe_tile")
        {
            if (!AIHoeFloor.HasWorkingHoe(server, player)) return "자연 바닥을 캘 수 있는 괭이가 없음";
            if (!AIHoeFloor.TryNaturalFloorAt(server, tr, default, target.Tile, out var tt, out int ts, out var oid, out bool immune) || immune)
                return "선택한 자연 바닥이 이미 없거나 면역임";
            return (int)tt != target.OreTileset || ts != target.Tileset || oid != target.Item ? "선택한 자연 바닥 종류가 바뀜" : null;
        }
        if (!em.Exists(target.Entity) || em.HasComponent<Disabled>(target.Entity)) return "선택한 물체가 이미 없음";
        if (em.HasComponent<EntityDestroyedCD>(target.Entity) && em.IsComponentEnabled<EntityDestroyedCD>(target.Entity)) return "선택한 물체가 파괴됨";
        if (!em.HasComponent<LocalTransform>(target.Entity)) return "선택한 물체의 위치를 확인할 수 없음";
        var pos = em.GetComponentData<LocalTransform>(target.Entity).Position;
        if (!AIVision.CanSee(AIBody.Pos(server, player), pos.xz)) return "선택한 물체가 보이지 않음";
        if (!math.all(AIBody.TileOf(pos) == target.Tile)) return "선택한 물체가 관측 위치에서 이동함";
        if (target.Kind == "pickup")
        {
            if (!em.HasBuffer<ContainedObjectsBuffer>(target.Entity) || !em.HasComponent<PickUpItemCD>(target.Entity)) return "선택한 바닥 물품이 바뀜";
            var contents = em.GetBuffer<ContainedObjectsBuffer>(target.Entity, true);
            if (contents.Length == 0 || contents[0].objectID != target.Item || contents[0].variation != target.Variation) return "선택한 바닥 물품의 종류가 바뀜";
            if (target.MaxYield >= 0 && contents[0].amount > target.MaxYield) return "선택한 바닥 물품의 수량이 관측 뒤 늘어남";
            if (em.GetComponentData<PickUpItemCD>(target.Entity).state == PickUpItemState.HasBeenPickedUp) return "선택한 바닥 물품이 이미 회수됨";
            return AIBody.BagHasRoomFor(server, player, target.Item) ? null : "선택한 바닥 물품을 담을 가방 여유가 없음";
        }
        if (!em.HasComponent<ObjectDataCD>(target.Entity) || !em.HasComponent<HealthCD>(target.Entity)) return "선택한 물체를 부술 수 없음";
        var data = em.GetComponentData<ObjectDataCD>(target.Entity);
        return data.objectID != target.Item || data.variation != target.Variation || em.GetComponentData<HealthCD>(target.Entity).health <= 0
            ? "선택한 물체의 종류 또는 상태가 바뀜" : null;
    }
    public AISkill Begin(AIGatherTarget target)
    {
        if (AIBrain.DestApproachWalkOnlyForBody && (target.Kind == "mine" || target.Kind == "root" || target.Kind == "break" || target.Kind == "hoe_tile"))
            return null;
        switch (target.Kind)
        {
            case "mine": return new MineSkill(target.Tile, false);
            case "root": return new RootSkill(target.Tile);
            case "break": return new BreakSkill(target.Entity);
            case "pickup": return TunnelSkill.FastWalk(target.Tile, "선택한 바닥 물품 회수");
            case "hoe_tile": return new HoeFloorSkill(AIHoeFloor.GatherRequest(target.Tile, target.Item, target.Key));
            default: return null;
        }
    }
    public AISkill Recovery(World server, Entity player, AIGatherTarget target)
    {
        if (target.Kind == "pickup" || target.Kind == "hoe_tile") return null;
        // Individual mining/harvesting already observes the normal pickup transfer. Only approach again when
        // an actual visible drop remains at the selected target, rather than inserting a wait after every hit.
        var em = server.EntityManager;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
            foreach (var entity in entities)
            {
                var pos = em.GetComponentData<LocalTransform>(entity).Position;
                if (!AIVision.CanSee(AIBody.Pos(server, player), pos.xz) || math.distance(pos.xz, (float2)target.Tile) > 1.5f) continue;
                var contents = em.GetBuffer<ContainedObjectsBuffer>(entity, true);
                if (contents.Length == 0 || contents[0].objectID == ObjectID.None || em.GetComponentData<PickUpItemCD>(entity).state == PickUpItemState.HasBeenPickedUp) continue;
                if (AIHubPolicyGame.ShouldSkipRecoveryDrop(server, player, pos, entity, contents[0].objectID)) continue;
                return TunnelSkill.FastWalk(target.Tile, "선택한 채집 대상 주변에 관측된 떨어진 물품 회수");
            }
        return null;
    }
    public Dictionary<ObjectID, int> Counts(World server, Entity player) => AIBody.InventoryCounts(server, player);
    public float3 Position(World server, Entity player) => AIBody.Pos(server, player);
    public bool DropLeft(World server, Entity player, AIGatherTarget target) => RootPull.DropLeft(server, player, target.Tile);   // rootfast
    // Allows a visible same-kind root to join when not on a protected base perimeter or door side and no explicit limit is active.
    public bool MayJoin(World server, Entity player, AIGatherTarget target) => target.Kind == "root" && Check(server, player, target) == null && !AIEdge.IsProtectedRoot(target.Tile) && AIExpedition.ActiveLimits().Count == 0;
    public bool RootGoal(World server, Entity player, out long count, out long progress, out long flying) => RootPull.Goal(server, player, out count, out progress, out flying);   // rootfast 목표 넘침 (AIBreakSkills.cs RootPull.Goal)
}

public sealed class AIGatherSkill : AISkill
{
    public readonly AIGatherSelection Selection;
    private AIGatherTarget[] _targets;   // rootfast: not readonly — an all-roots group takes in touching roots (Array.Resize in TakeIn)
    private readonly IAIGatherRuntime _world;
    private readonly Dictionary<ObjectID, int> _last = new Dictionary<ObjectID, int>();
    private readonly Dictionary<ObjectID, long> _received = new Dictionary<ObjectID, long>();
    private AISkill _child;
    private int _index, _completed, _skipped;
    private bool _recovering, _cleaned;
    private float _settleUntil = -1f;
    private readonly Dictionary<string, (long acquired, long received)> _limitStarts = new Dictionary<string, (long, long)>();
    private readonly HashSet<string> _seenResources = new HashSet<string>();
    // rootfast (Core/AIRootFast.cs): whether the selection contains only roots, the roots taken in (their
    // keys), how many, the root just cut, and the roots seen touching the group
    private bool _allRoots;   // rootfast
    private readonly HashSet<string> _joinedKeys = new HashSet<string>(StringComparer.Ordinal);   // rootfast 재검수 N2: the roots taken in, by Key (PickNext moves targets, so not by place)
    private int _taken;   // rootfast
    private int2 _lastCut;   // rootfast
    private bool _hasCut;   // rootfast
    private readonly List<(int2 p, int tileset)> _joining = new List<(int2, int)>();   // rootfast
    // rootfast 목표 넘침 (impl-fix.md): the hold of the next root's start (AIRootFast.HoldNext) — since when, since when no wood
    // flies while held, since when the count is in the bag (-1: not)
    private float _holdAt = -1f;   // rootfast
    private float _noFlyAt = -1f;   // rootfast
    private float _fullAt = -1f;   // rootfast
    public IReadOnlyDictionary<ObjectID, long> Received => _received;
    public int CompletedTargets => _completed;
    private static bool IsDestructiveTarget(AIGatherTarget t)
        => t != null && (t.Kind == "mine" || t.Kind == "root" || t.Kind == "break");
    private static bool IsDestructiveChild(AISkill child)
        => child is MineSkill || child is RootSkill || child is BreakSkill || (child != null && child.CanDigOrFill);
    public override bool CanDigOrFill
    {
        get
        {
            if (IsDestructiveChild(_child)) return true;
            if (_targets != null)
                for (int i = _index; i < _targets.Length; i++)
                    if (IsDestructiveTarget(_targets[i])) return true;
            return false;
        }
    }
    public AIGatherSelection RemainingSelection => new AIGatherSelection(Selection.Player, Selection.Key,
        new List<AIGatherTarget>(_targets).GetRange(_index, _targets.Length - _index));
    public AIGatherSkill(AIGatherSelection selection, IAIGatherRuntime runtime = null)
    {
        Selection = selection; _targets = selection.Targets; _world = runtime ?? new AIGatherRuntime(); Name = "묶음 채집";
        SetWorkKey(selection.Key, BuildWorkKey(selection));
    }
    private static FailureWorkKeyFact BuildWorkKey(AIGatherSelection selection)
    {
        if (selection == null || selection.Count == 0) return FailureWorkKeyFact.Plain(selection?.Key ?? "gather:");
        var items = new List<(string rawKey, string shape, bool coord, int2 tile)>();
        foreach (var t in selection.Targets)
        {
            string s = t.Kind == "mine" ? "mine:#,#" : t.Kind == "root" ? "root:#,#" : t.Kind == "break" ? "break:#:#" : t.Kind == "pickup" ? "drop:#:#" : t.Kind;
            items.Add((t.Key ?? "", s, t.Kind == "mine" || t.Kind == "root", t.Tile));
        }
        items.Sort((a, b) => string.CompareOrdinal(a.rawKey, b.rawKey));
        string norm = AIFailureText.CapNormalizedKey("gather:" + items[0].shape);
        var last = items[items.Count - 1];
        return last.coord ? FailureWorkKeyFact.AtTile(norm, last.tile.x, last.tile.y) : FailureWorkKeyFact.Named(selection.Key ?? norm, norm);
    }
    public override bool Start(World server, Entity player, float now)
    {
        if (Selection.Player != player || _targets.Length == 0) { Status = SkillStatus.Failed; Reason = "채집 대상 또는 캐릭터가 바뀜"; return false; }
        _allRoots = AIRootFast.AllRoots(Array.ConvertAll(_targets, t => t.Kind));   // rootfast
        foreach (var pair in _world.Counts(server, player)) _last[pair.Key] = pair.Value;
        foreach (var limit in AIExpedition.ActiveLimits()) LocalAcquired(limit);
        Discoveries(AIObservation.Take(server, player, true), false);
        if (_allRoots) { Facts.Add(AIRootFast.StartWords(_targets.Length)); return true; }   // rootfast
        Facts.Add($"선택 당시 고정 대상 {_targets.Length}개. 대상 수와 실제 가방 확보량을 별도로 기록.");
        return true;
    }
    private void Count(World server, Entity player) => AIGatheringRules.Observe(_last, _world.Counts(server, player), _received);
    private long LocalAcquired(ExpeditionLimit limit)
    {
        long received = 0;
        if (Enum.TryParse(limit.Item, true, out ObjectID item)) _received.TryGetValue(item, out received);
        string key = limit.OrderId + ":" + limit.Item;
        if (!_limitStarts.TryGetValue(key, out var start)) { start = (limit.Acquired, received); _limitStarts[key] = start; }
        return Math.Max(limit.Acquired, start.acquired + received - start.received);
    }
    // The brain's existing watch supplies visible observations. A new fact wakes judgement without
    // stopping this body, expanding the frozen selection, or treating each completed target as a new decision.
    public void ObserveDiscoveries(AIObservation observation) => Discoveries(observation, true);
    private void Discoveries(AIObservation observation, bool report)
    {
        if (observation == null || _cleaned || Status != SkillStatus.Running) return;
        var fresh = new List<string>();
        if (_allRoots && report) Joinable(observation);   // rootfast
        foreach (var root in observation.rootTiles)
            Notice("root:" + root.p.x + "," + root.p.y + ":" + root.tileset,
                "새로 보이는 뿌리 " + root.p.x + "," + root.p.y, report, fresh);
        foreach (var wall in observation.wallTiles)
            if (wall.ore && !wall.immune) Notice("ore:" + wall.p.x + "," + wall.p.y + ":" + wall.oreTileset,
                "새로 보이는 광맥 " + wall.p.x + "," + wall.p.y, report, fresh);
        foreach (var item in observation.items)
        {
            var tile = AIBody.TileOf(item.pos);
            // Drops at selected targets are already covered by recovery, not an unrelated new task.
            if (Array.Exists(_targets, t => math.all(t.Tile == tile))) continue;
            Notice("drop:" + tile.x + "," + tile.y + ":" + item.id,
                "새로 보이는 바닥 물품 " + item.id + " @" + tile.x + "," + tile.y, report, fresh);
        }
        foreach (var item in observation.objects)
        {
            var tile = AIBody.TileOf(item.pos);
            Notice("object:" + tile.x + "," + tile.y + ":" + item.id,
                "새로 보이는 물체 " + item.id + " @" + tile.x + "," + tile.y, report, fresh);
        }
        if (fresh.Count > 0) ObserveOnce("new-visible:" + string.Join("|", fresh),
            string.Join("; ", fresh) + "." + AIFieldText.DiscoveryTail, lowerOnly: true);
    }
    private void Notice(string key, string fact, bool report, List<string> fresh)
    { if (_seenResources.Add(key) && report) fresh.Add(fact); }
    private bool StartChild(World server, Entity player, float now, AISkill child)
    {
        _child = child;
        if (_child == null) return false;
        _child.StartTime = now; _child.StartPos = _world.Position(server, player);
        return _child.Start(server, player, now);
    }
    private void CloseChild(World server)
    {
        if (_child == null) return;
        Facts.Add(_child.Name + ": " + _child.Reason); Facts.AddRange(_child.Facts);
        AIFarmRoots.Ended(_child);   // a field plot's root cut inside the group counts as the farm goal's own
        _child.Cleanup(server); _child = null;
    }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_cleaned || Status != SkillStatus.Running) return BodyInput.Idle;
        Count(server, player);
        if (AIBrain.DestApproachWalkOnlyForBody && IsDestructiveChild(_child))
        {
            CloseChild(server);
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + Summary(), "기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + SummaryShape()));
        }
        if (_allRoots && _joining.Count > 0) TakeIn(server, player);   // rootfast
        if (_settleUntil >= 0f)
        {
            if (_allRoots && AIRootFast.SettleOver(_world.DropLeft(server, player, _targets[_index]), now, _settleUntil)) _settleUntil = now;   // rootfast
            if (now < _settleUntil) return BodyInput.Idle;
            if (_targets[_index].Kind == "pickup" && _world.Check(server, player, _targets[_index]) == null)
                return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("선택한 바닥 물품이 회수 접근 후에도 남아 있음. " + Summary(), "선택한 바닥 물품이 회수 접근 후에도 남아 있음. " + SummaryShape()));
            _settleUntil = -1f; _completed++; _index++; _recovering = false;
        }
        while (_index < _targets.Length)
        {
            if (_child == null)
            {
                if (_allRoots && _hasCut) PickNext(server, player);   // rootfast
                string changed = _world.Check(server, player, _targets[_index]);
                if (changed != null)
                { _skipped++; Facts.Add(_targets[_index].Key + ": " + changed); _index++; continue; }
                string limited = AIGathering.LimitTarget(server, player, _targets[_index], LocalAcquired);
                if (limited != null)
                {
                    ObserveOnce("explicit-max-" + _index + ":" + limited, limited);
                    return BodyInput.Idle;
                }
                if (_allRoots && HoldRoot(server, player, now)) return BodyInput.Idle;   // rootfast 목표 넘침: the wood flying in reaches the goal — no new root (the goal is completed by the bag only)
                if (AIBrain.DestApproachWalkOnlyForBody && IsDestructiveTarget(_targets[_index]))
                    return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + Summary(), "기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + SummaryShape()));
                RootPull.NextStart(now, "묶음 " + (_index + 1) + "번째", _targets[_index].Kind == "root" ? "group#" + (_index + 1) + (_joinedKeys.Contains(_targets[_index].Key) ? "+join" : "") : null);   // rootfast
                var nextChild = _world.Begin(_targets[_index]);
                if (AIBrain.DestApproachWalkOnlyForBody && IsDestructiveChild(nextChild))
                    return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + Summary(), "기지 안 벽 보호(WalkOnly) 접근 중이라 채집 파기 중단. " + SummaryShape()));
                if (!StartChild(server, player, now, nextChild))
                {
                    var kid = _child; string reason = _child?.Reason ?? "지원되는 채집 실행이 없음"; CloseChild(server);
                    if (kid != null && kid.End == SkillEnd.TargetGone) { _skipped++; Facts.Add(_targets[_index].Key + ": " + reason); _index++; continue; }
                    if (_allRoots && _joinedKeys.Contains(_targets[_index].Key)) { _skipped++; Facts.Add(_targets[_index].Key + ": 덧붙인 뿌리 시작 못 함 — " + reason); _index++; continue; }   // rootfast
                    return Finish(SkillStatus.Failed, kid != null
                        ? Carry(kid, $"선택 묶음 {_index + 1}번째 시작 불가: ", ". " + Summary(), "선택 묶음 #번째 시작 불가: ", ". " + SummaryShape())
                        : NoteWalk(WalkFailWords.Of("", $"선택 묶음 {_index + 1}번째 시작 불가: {reason}. {Summary()}", null, null, "", NavFail.None, null, "", $"선택 묶음 #번째 시작 불가: {reason}. {SummaryShape()}")));
                }
            }
            BodyInput input = _child.Tick(server, player, now);
            Count(server, player);
            if (_child.Status == SkillStatus.Running) return input;
            bool success = _child.Status == SkillStatus.Done; string why = _child.Reason; var ended = _child;
            bool goneOther = !success && BreakSkill.GoneOther(_child);   // 검수 1 중2 (c): someone else took the member — the group goes on
            CloseChild(server);
            if (goneOther) { _skipped++; Facts.Add(_targets[_index].Key + ": " + why); _index++; _recovering = false; continue; }
            if (!success && ended.End == SkillEnd.TargetGone) { _skipped++; Facts.Add(_targets[_index].Key + ": " + why); _index++; _recovering = false; continue; }
            if (_allRoots && !success && _joinedKeys.Contains(_targets[_index].Key)) { _skipped++; Facts.Add(_targets[_index].Key + ": 덧붙인 뿌리 " + (_recovering ? "회수" : "채집") + " 실패 — " + why); _index++; _recovering = false; continue; }   // rootfast
            if (!success) return Finish(SkillStatus.Failed, Carry(ended, $"선택 묶음 {_index + 1}번째 {(_recovering ? "회수" : "채집")} 실패: ", ". " + Summary(), $"선택 묶음 #번째 {(_recovering ? "회수" : "채집")} 실패: ", ". " + SummaryShape()));
            if (!_recovering)
            {
                _recovering = true;
                if (_allRoots) { _lastCut = _targets[_index].Tile; _hasCut = true; }   // rootfast
                var recovery = _world.Recovery(server, player, _targets[_index]);
                if (_allRoots && recovery != null && !_world.DropLeft(server, player, _targets[_index])) recovery = null;   // rootfast: its drops all fly in
                if (recovery != null)
                {
                    if (!StartChild(server, player, now, recovery))
                    { var kid = _child; CloseChild(server); return Finish(SkillStatus.Failed, Carry(kid, "대상 처리 후 회수 접근 실패: ", ". " + Summary(), "대상 처리 후 회수 접근 실패: ", ". " + SummaryShape())); }
                    continue;
                }
                if (_targets[_index].Kind != "pickup")
                { _completed++; _index++; _recovering = false; continue; }
            }
            // Allow the game's normal pickup transfer; this is an observation window, not an assumed item reward.
            _settleUntil = now + 3f;
            return BodyInput.Idle;
        }
        return Finish(SkillStatus.Done, "선택한 묶음 처리 종료. " + Summary());
    }
    private string Summary()
    {
        if (_allRoots) return FastSummary();   // rootfast
        var amounts = new List<string>(); foreach (var pair in _received) amounts.Add(pair.Key + "+" + pair.Value);
        amounts.Sort(StringComparer.Ordinal);
        return $"완료 대상 {_completed}/{_targets.Length}, 사라짐/변경 {_skipped}, 관측 가방 증가 [{string.Join(", ", amounts)}]. 새 대상은 포함하지 않음";
    }
    private string SummaryShape()
    {
        if (_allRoots) return FastSummaryShape();
        var amounts = new List<string>(); foreach (var pair in _received) amounts.Add(pair.Key + "+#");
        amounts.Sort(StringComparer.Ordinal);
        return $"완료 대상 #/#, 사라짐/변경 #, 관측 가방 증가 [{string.Join(", ", amounts)}]. 새 대상은 포함하지 않음";
    }
    // rootfast (나): the next target — of those left, one in reach of the body first (no walk), else the nearest to the root just cut
    private void PickNext(World server, Entity player)   // rootfast
    {
        if (_index >= _targets.Length - 1) return;
        var left = new List<(int x, int y)>();
        for (int i = _index; i < _targets.Length; i++) left.Add((_targets[i].Tile.x, _targets[i].Tile.y));
        var me = _world.Position(server, player);
        int k = AIRootFast.Next(left, (_lastCut.x, _lastCut.y), (me.x, me.z));
        if (k <= 0) return;
        var t = _targets[_index]; _targets[_index] = _targets[_index + k]; _targets[_index + k] = t;
    }
    // rootfast 뿌리 남은 결함 ③ (rootfix2; live-result.md 4절: the roots taken in were never cut — R6a-가는길에들름 measured
    // what was left to 'the running gather' from the group's first member, its key, so along a line it grew and a visible
    // target was taken first): the root this group cuts now or next (its target at _index). The gather script reads it as
    // the running gather's place (AIBrain.GatherScript.cs → GatherFacts.RunAt). Other groups measure from their running key
    // 버섯 부수기 무진척: the key of the member this group works on now ("break:<index>:<version>", "mine:x,y" …; "" past the end)
    public string NowKey => _index < _targets.Length ? _targets[_index].Key : "";
    public bool RootNow(out int2 tile)   // rootfast
    {
        tile = _index < _targets.Length ? _targets[_index].Tile : default;
        return _allRoots && _index < _targets.Length;
    }
    // rootfast 목표 넘침 (impl-fix.md; live-result.md 3절): before the next root starts — the measured wood step's progress (the
    // bag's count, as its completion) and the wood flying in reach the count: hold the start (AIRootFast.HoldNext) until the
    // wood is in (the goal check ends the step and this group with it) or did not come in (the group cuts again). Only the
    // start is held: the goal is never completed by wood not in the bag. One line and one fact at each end of a hold
    private bool HoldRoot(World server, Entity player, float now)   // rootfast
    {
        bool goal = _world.RootGoal(server, player, out long count, out long progress, out long flying);
        if (!goal) count = 0;
        if (goal && progress >= count) { if (_fullAt < 0f) _fullAt = now; } else _fullAt = -1f;
        if (_holdAt < 0f || flying > 0) _noFlyAt = -1f; else if (_noFlyAt < 0f) _noFlyAt = now;
        bool hold = AIRootFast.HoldNext(count, progress, flying, _holdAt >= 0f, _holdAt < 0f ? 0f : now - _holdAt, _noFlyAt < 0f ? 0f : now - _noFlyAt, _fullAt < 0f ? 0f : now - _fullAt);
        string item = ObjectID.Wood.ToString();
        if (hold)
        {
            if (_holdAt >= 0f) return true;
            _holdAt = now;
            Facts.Add(AIRootFast.HoldWords(item, count, progress, flying));
            RootPull.HoldLog(AIRootFast.HoldLine("hold", item, count, progress, flying, -1f));
            return true;
        }
        if (_holdAt < 0f) return false;
        float waited = now - _holdAt; _holdAt = -1f; _noFlyAt = -1f;
        Facts.Add(AIRootFast.ResumeWords(item, count, progress, flying, waited));
        RootPull.HoldLog(AIRootFast.HoldLine("go", item, count, progress, flying, waited));
        return false;
    }
    // rootfast (나): roots that came into view touching the group (its kind) are queued instead of reported; TakeIn vets them
    private void Joinable(AIObservation observation)   // rootfast
    {
        int tileset = _targets[0].Tileset;
        var group = new List<(int x, int y)>();
        foreach (var t in _targets) group.Add((t.Tile.x, t.Tile.y));
        foreach (var j in _joining) group.Add((j.p.x, j.p.y));
        foreach (var root in observation.rootTiles)
        {
            string key = "root:" + root.p.x + "," + root.p.y + ":" + root.tileset;
            if (_seenResources.Contains(key) || !AIRootFast.Joins(root.p.x, root.p.y, root.tileset, tileset, group, _taken + _joining.Count)) continue;
            _seenResources.Add(key); _joining.Add((root.p, root.tileset)); group.Add((root.p.x, root.p.y));
        }
    }
    // rootfast (나): a queued root that may join (in view, the group's kind, not on the base edge, no user ceiling) goes to the
    // end of the targets; one that may not is reported as new, as before
    private void TakeIn(World server, Entity player)   // rootfast
    {
        var fresh = new List<string>();
        foreach (var j in _joining)
        {
            var t = new AIGatherTarget("root", "root:" + j.p.x + "," + j.p.y, "root:" + j.tileset,
                j.p, Entity.Null, ObjectID.Wood, 0, j.tileset, false, 0, _targets[0].Progress);
            if (_taken < AIRootFast.AppendMax && _world.MayJoin(server, player, t))
            {
                Array.Resize(ref _targets, _targets.Length + 1); _targets[_targets.Length - 1] = t; _taken++; _joinedKeys.Add(t.Key);
                Facts.Add("rootfast: 묶음에 붙은 뿌리 (" + j.p.x + "," + j.p.y + ")가 새로 보여 덧붙임(" + _taken + "/" + AIRootFast.AppendMax + ")");
            }
            else fresh.Add("새로 보이는 뿌리 " + j.p.x + "," + j.p.y);
        }
        _joining.Clear();
        if (fresh.Count > 0) ObserveOnce("new-visible:" + string.Join("|", fresh), string.Join("; ", fresh) + "." + AIFieldText.DiscoveryTail, lowerOnly: true);
    }
    private string FastSummary()   // rootfast
    {
        var amounts = new List<string>(); foreach (var pair in _received) amounts.Add(pair.Key + "+" + pair.Value);
        amounts.Sort(StringComparer.Ordinal);
        return AIRootFast.SummaryWords(_completed, _targets.Length, _taken, _skipped, string.Join(", ", amounts), RootPull.FlyingText());
    }
    private string FastSummaryShape()
    {
        var amounts = new List<string>(); foreach (var pair in _received) amounts.Add(pair.Key + "+#");
        amounts.Sort(StringComparer.Ordinal);
        return AIRootFast.SummaryWordsShape(string.Join(", ", amounts), RootPull.FlyingShape());
    }
    internal override bool TryGetActiveRootTile(out int2 tile)
    {
        if (_child != null && _child.Status == SkillStatus.Running) return _child.TryGetActiveRootTile(out tile);
        tile = default;
        return false;
    }
    public override string Progress(World server, Entity player) => Summary() + (_child == null ? "" : "; " + _child.Progress(server, player));
    public override void Cleanup(World server) { if (_cleaned) return; _cleaned = true; CloseChild(server); }
}
