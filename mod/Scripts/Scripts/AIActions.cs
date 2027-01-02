// Candidate factories and checks immediately before applying a choice.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed class AIAction
{
    public Func<AICandidate, AISkill> Make;                  // null: starts no skill ("continue")
    public Func<World, Entity, AICandidate, string> Stale;   // null: nothing of its own to check
}

public static class AIActions
{
    private static readonly Dictionary<string, AIAction> Kinds = new Dictionary<string, AIAction>
    {
        ["mine"] = new AIAction { Make = c => new MineSkill(c.tile, false), Stale = MineStale },
        ["pickup"] = new AIAction { Make = c => TunnelSkill.FastWalk(c.tile, "아이템"), Stale = PickupStale },
        ["explore"] = new AIAction { Make = c => AITravel.Make(c), Stale = (w, p, c) => AITravel.Stale(w, p, c) },
        ["travel"] = new AIAction { Make = c => AITravel.Make(c), Stale = (w, p, c) => AITravel.Stale(w, p, c) },
        ["travel_turn"] = new AIAction { Stale = (w, p, c) => AITravel.Stale(w, p, c) },
        ["farwalk"] = new AIAction { Make = c => TunnelSkill.FarWalk(c.farRoute, c.targetLabel, c.farRouteOnBoat), Stale = (w, p, c) => AIFarExplore.Stale(w, p, c) },
        ["destfarwalk"] = new AIAction { Make = c => TunnelSkill.DestFarWalk(c.farRoute, c.farGoalTile, c.targetLabel, c.farAvoidFled, c.farExemptAvoid, c.farIsFrontier, c.farRouteOnBoat), Stale = (w, p, c) => AIDestGlobalPath.Stale(w, p, c) },
        ["gather_group"] = new AIAction { Make = c => AIGathering.Make(c), Stale = (w, p, c) => AIGathering.Stale(w, p, c) },
        ["follow"] = new AIAction { Make = c => new FollowSkill(c.entity, string.IsNullOrEmpty(c.targetLabel) ? "호스트" : c.targetLabel, c.offScreen, c.lastKnown) },   // N2: off screen
        ["wait"] = new AIAction { Make = c => c.entity != Unity.Entities.Entity.Null ? (AISkill)new HostWatchSkill(c.entity, c.targetLabel) : new WaitSkill(AIBrain.Settings().waitSeconds) { Key = string.IsNullOrEmpty(c.key) ? "wait" : c.key } },
        // Gathering and exploration avoid explosive walls at entry and on every replan.
        ["dig"] = new AIAction { Make = c => new TunnelSkill(c.tile, c.digWall, c.digOpenEnough, c.targetLabel) { CloseWall = c.digFillOnly ? TunnelSkill.WallsClosed : null, EdgeOk = c.digEdgeOk, AvoidFled = c.digAvoidFled, Arrive = c.digArrive, AvoidExplosive = c.digAvoidExplosive, WalkOnly = c.digWalkOnly, NoExplosive = c.exploreDig != 0 || AIBrain.GatherScriptGoal, MaxFills = c.digMaxFills }, Stale = DigStale },
        // 폭발 벽 2차 C5: the gather script's R6x: one swing at the way's explosive wall
        ["detonate"] = new AIAction { Make = c => new DetonateSkill(c.tile), Stale = (w, p, c) => AIDetonate.ScriptStale(w, c) },
        ["eat"] = new AIAction { Make = c => new EatSkill(c.itemId, c.itemVariation) { CombatOwned = c.combatHeal || AIBrain.InCombatNow || AICombatChoices.On }, Stale = EatStale },
        ["craft"] = new AIAction { Make = c => AICraft.Make(c), Stale = (w, p, c) => AICraft.Stale(w, p, c) },
        ["maintain"] = new AIAction { Make = c => AIMaintenance.Make(c), Stale = (w, p, c) => AIMaintenance.Stale(w, p, c) },
        ["break"] = new AIAction { Make = c => new BreakSkill(c.entity), Stale = BreakStale },
        ["grave"] = new AIAction { Make = c => c.key != null && c.key.StartsWith(AIGrave.GroundKeyHead, StringComparison.Ordinal) ? (AISkill)new GroundWaitSkill(c.key) : new BreakSkill(c.entity, true) { SafeStand = c.graveHasSafeStand ? (int2?)c.graveSafeStand : null, AvoidFled = c.digAvoidFled }, Stale = (w, p, c) => AIGrave.Stale(w, p, c) },
        ["place"] = new AIAction { Make = c => c.placeAt ? MakePlaceAt(c) : new PlaceSkill(c.itemId), Stale = PlaceStale },
        // 코어-안전지대 단계 2: the base edge (AIEdge.cs)
        ["edgefill"] = new AIAction { Make = c => new EdgeFillSkill(c.edgeGap, c.tiles, null, c.key.EndsWith(":out")) },   // user decision A: ":out" closes from outside
        ["doorpass"] = new AIAction { Make = c => new DoorPassSkill(c.tile) },   // test command / not offered now (walking passes own doors)
        ["doorclose"] = new AIAction { Make = c => new DoorCloseSkill(c.tile) },
        // 코어-안전지대 단계 3: keeping the base (AIEdge.Guard.cs)
        ["edgerepair"] = new AIAction { Make = c => new EdgeFillSkill(c.edgeGap, c.tiles, c.group ?? c.tiles, c.key.EndsWith(":out")) },
        ["edgepickup"] = new AIAction { Make = c => new PickupSkill(c.tile, float.IsNaN(c.dest.x) ? (int2?)null : new int2((int)c.dest.x, (int)c.dest.y), c.pickupStandOnly ? c.pickupStand : (int2?)null, c.pickupStandOnly) },
        ["edgemat"] = new AIAction { Make = c => new MineSkill(c.tile, false), Stale = MineStale },   // running, its key is mine:x,y (GuardCandidates leaves it out then)
        ["basemove"] = new AIAction { Make = c => new BaseMoveSkill(c.key.Substring("basemove:".Length)) },   // 기지 설계 ②단계 N9: one move of the base design (AIBaseTidyRun)
        ["basedig"] = new AIAction { Make = c => new BaseDigSkill(c.key.Substring("basedig:".Length)) },   // 기지 넓히기 W2: one turn of the widen dig job (AIBaseWidenRun)
        ["groundfix"] = new AIAction { Make = c => AIFarmGroundFixRun.Make(c) },   // the hoe step's ground fix of one farm plan tile (AIFarmGroundFixRun.OfferForScript)
        ["store"] = new AIAction { Make = c => new StoreSkill(c.entity, c.itemId) },
        ["inventory"] = new AIAction { Make = c => new InventorySkill(c.inventory), Stale = (w, p, c) => AIInventory.Stale(w, p, c.inventory) },
        ["placetiles"] = new AIAction { Make = c => new PlaceTilesSkill(c.itemId, c.tiles) },   // 제작대-놓기 §2.11: a place goal's rect / line
        ["take"] = new AIAction { Make = c => new TakeSkill(c.entity, c.itemId, c.itemCount) },
        ["farm"] = new AIAction { Make = c => AIFarm.Make(c), Stale = (w, p, c) => AIFarm.Stale(w, p, c) },
        ["cook"] = new AIAction { Make = c => AICook.Make(c), Stale = (w, p, c) => AICook.Stale(w, p, c) },
        ["cookwait"] = new AIAction { Make = c => new WaitSkill(c.waitSeconds) { Key = c.key }, Stale = (w, p, c) => AICook.Stale(w, p, c) },
        ["farmwait"] = new AIAction { Make = c => new WaitSkill(c.waitSeconds) { Key = c.key }, Stale = (w, p, c) => AIFarm.WaitStale(w, p, c) },
        ["dropwait"] = new AIAction { Make = c => new WaitSkill(c.waitSeconds) { Key = c.key } },   // a place goal's facility on the ground, within reach: the game pulls it in (AIPlaceGoal.GoDrop)
        ["smelt"] = new AIAction { Make = c => AISmelt.Make(c), Stale = (w, p, c) => AISmelt.Stale(w, p, c) },   // 2026-11-08 자동 가공
        ["smeltwait"] = new AIAction { Make = c => AISmelt.Make(c), Stale = (w, p, c) => AISmelt.Stale(w, p, c) },
        ["sleep"] = new AIAction { Make = c => AIBed.Make(c), Stale = (w, p, c) => AIBed.Stale(w, p, c) },   // 2026-11-08 gap M2: a bed from the life tree
        ["root"] = new AIAction { Make = c => new RootSkill(c.tile), Stale = RootStale },
        ["hoe_tile"] = new AIAction { Make = c => new HoeFloorSkill(AIHoeFloor.GatherRequest(c.tile, c.itemId, c.key)), Stale = HoeTileStale },
        ["clear_floor"] = new AIAction { Make = c => AIClearFloor.Make(c), Stale = AIClearFloor.Stale },
        ["away"] = new AIAction { Make = c => c.key == KeepAwaySkill.FarKey ? new KeepAwaySkill(KeepAwaySkill.FarDist, KeepAwaySkill.FarSeconds, c.tile) { Key = KeepAwaySkill.FarKey, WorkKey = FailureWorkKeyFact.Plain(KeepAwaySkill.FarKey) } : new KeepAwaySkill(5f, 3f, c.tile), Stale = AwayStale },
        ["retreat"] = new AIAction { Make = c => new RetreatSkill(c.tile, string.IsNullOrEmpty(c.targetLabel) ? "코어 스폰 자리" : c.targetLabel, c.retreatInside, c.retreatRoute) },   // 단계 3: retreatInside = the point is inside the base
        ["continue"] = new AIAction { Stale = ContinueStale },
    };

    private static PlaceSkill MakePlaceAt(AICandidate c)
    {
        bool isOut = c.key != null && c.key.EndsWith(":out", StringComparison.Ordinal);
        string raw = isOut ? c.key : $"place:{c.itemId}@{c.tile.x},{c.tile.y}";
        var wk = isOut
            ? FailureWorkKeyFact.Named(raw, $"place:{c.itemId}@#,#" + ":out")
            : FailureWorkKeyFact.AtTile($"place:{c.itemId}@#,#", c.tile.x, c.tile.y);
        return new PlaceSkill(c.itemId, c.tile, false, c.placeStand, c.placeStandOnly)
        {
            PlanSlot = c.placePlanSlot, DebtFill = c.placeDebtFill, Key = raw, WorkKey = wk
        };
    }

    private static AIAction Of(AICandidate c) => c.kind != null && Kinds.TryGetValue(c.kind, out var a) ? a : null;

    // the skill the candidate starts (null: none, as for "continue" or an unknown kind)
    public static AISkill Make(AICandidate c)
    {
        var a = Of(c);
        var s = a?.Make == null ? null : a.Make(c);
        if (s != null && !s.WorkKey.HasValue)
        {
            if (c.kind == "cookwait") s.WorkKey = FailureWorkKeyFact.Named(s.Key, "cookwait:#:#");
            else if (c.kind == "dropwait") s.WorkKey = FailureWorkKeyFact.AtTile("dropwait:#,#", c.tile.x, c.tile.y);
            else if (c.kind == "farmwait") s.WorkKey = FailureWorkKeyFact.AtTile("farmwait:#,#", c.tile.x, c.tile.y);
            else if (c.kind == "grave" && s is GroundWaitSkill) s.WorkKey = FailureWorkKeyFact.AtTile(AIGrave.GroundKeyHead + "#,#", c.tile.x, c.tile.y);
        }
        return s;
    }

    // A null result means the candidate is still valid.
    public static string Stale(World server, Entity player, AICandidate c)
    {
        string expeditionStale = AIExpedition.Stale(c);
        if (expeditionStale != null) return expeditionStale;
        if (c.kind == "expedition_resume") return c.resume == null ? "재개 대상이 없음" : Stale(server, player, c.resume);
        string gatheringLimit = AIGathering.LimitReason(server, player, c);
        if (gatheringLimit != null) return gatheringLimit;
        string lifeStale = AILife.ExecuteStale(c);
        if (lifeStale != null) return lifeStale;
        if (c.kind == "stop_action")
        {
            var current = AIBody.Current;
            bool running = current != null && current.Status == SkillStatus.Running;
            if (c.run == 0) return running ? "중단 관측 뒤 새 실행이 시작됨" : null;
            return AIRunGate.ContinueStale(c.run, running, current?.Run ?? 0, "", current?.Key ?? "");
        }
        var a = Of(c);
        return a?.Stale == null ? null : a.Stale(server, player, c);
    }

    private static string MineStale(World server, Entity player, AICandidate c)
    {
        var tr = new AITileReader(server);
        tr.Read(c.tile, out var cell);
        if (!cell.HasWall) return "대상 벽이 이미 없음";
        if (cell.HasImmune) return AIMapWhy.ImmuneWallReason;
        if (AIWallData.TryGet(server, cell.Wall.tileset, out _, out _, out ObjectID obj) && AIWayLayer.PlacedWallCloser(server, player)(c.tile, obj))
            return "기지 안 놓인 벽으로 분류되어 채집 불가";
        if (AIEdge.IsProtectedGatherWall(c.tile)) return "공용 기지·기지 범위 벽이라 채집 불가";
        return null;
    }

    private static string RootStale(World server, Entity player, AICandidate c)
    {
        if (!RootSkill.IsRoot(new AITileReader(server), c.tile)) return "대상 큰 뿌리가 이미 없음";
        if (AIEdge.IsProtectedRoot(c.tile)) return "공용 기지 둘레·문 옆 큰 뿌리라 채집 불가";
        return null;
    }

    private static string HoeTileStale(World server, Entity player, AICandidate c)
    {
        if (!AIHoeFloor.HasWorkingHoe(server, player)) return "자연 바닥을 캘 수 있는 괭이가 없음";
        if (!AIHoeFloor.TryNaturalFloorAt(server, c.tile, out var tt, out int ts, out var oid, out bool immune))
            return "대상 자연 바닥이 이미 없음";
        if (immune) return AIMapWhy.ImmuneWallReason;
        if (c.itemId != ObjectID.None && oid != c.itemId) return "대상 자연 바닥 종류가 바뀜";
        if (c.tileType > 0 && (int)tt != c.tileType) return "대상 자연 바닥 종류가 바뀜";
        if (c.tileset > 0 && ts != c.tileset) return "대상 자연 바닥 종류가 바뀜";
        return null;
    }

    private static string BreakStale(World server, Entity player, AICandidate c)
    {
        if (!BreakSkill.IsAlive(server.EntityManager, c.entity)) return "대상 물체가 이미 없음";
        return null;
    }

    // a place option on a tile: the tile can no longer take it (filled, a wall, the AI on it, ...)
    private static string PlaceStale(World server, Entity player, AICandidate c)
    {
        if (!c.placeAt) return null;
        if (!AIPlaceSpot.ForTile(server, player, c.itemId, c.tile, false, null, c.placeStand, out _, out string why, out _, out _, out _, out bool targetGone))
        {
            if (c.placeDebtFill)
            {
                if (targetGone) AIBrain.DigFillDebtAlreadyWalled(c.tile);
                else AIBrain.DigFillDebtStale(c.tile, why);
            }
            return why;
        }
        return null;
    }

    private static string PickupStale(World server, Entity player, AICandidate c)
    {
        var o = AIObservation.Take(server, player, false);
        bool still = false;
        foreach (var i in o.items) if (math.distance(i.pos.xz, (float2)c.tile) < 1.2f) still = true;
        if (!still) return "아이템이 이미 없음";
        return null;
    }

    private static string AwayStale(World server, Entity player, AICandidate c)
    {
        if (!KeepAwaySkill.Nearest(server, player, out float ad, out _, out _)) return "보이는 적이 없음";
        if (ad >= (c.key == KeepAwaySkill.FarKey ? KeepAwaySkill.FarDist : 5f)) return $"가장 가까운 적과 이미 {ad:F1}칸";
        return null;
    }

    private static string EatStale(World server, Entity player, AICandidate c)
    {
        AIBody.InventoryCounts(server, player).TryGetValue(c.itemId, out int have);
        if (have <= 0) return "먹을 것이 이미 없음";
        if (AIVitals.IsInstantHealingPotionOnCooldown(server, player, c.itemId, c.itemVariation, out float cd))
            return $"치유 물약 재사용 대기 중({cd:F1}초 남음)";
        return null;
    }

    private static string ContinueStale(World server, Entity player, AICandidate c)
    {
        if (AIBody.Current == null || AIBody.Current.Status != SkillStatus.Running) return "계속할 기술이 이미 끝남";
        // The same key can start a new run between selection and application.
        if (!string.IsNullOrEmpty(c.key) && AIBody.Current.Key != c.key) return $"계속하라던 행동이 이미 바뀜({c.key}→{AIBody.Current.Key})";
        return AIRunGate.ContinueStale(c.run, true, AIBody.Current.Run, c.key, AIBody.Current.Key);
    }

    private static string DigStale(World server, Entity player, AICandidate c)
    {
        // only a target in view can be checked (a remembered one out of view is checked on arrival)
        if (c.digWall && AIVision.CanSee(AIBody.Pos(server, player), c.tile))
        {
            var tr = new AITileReader(server);
            tr.Read(c.tile, out var cell);
            if (!cell.HasWall && !cell.HasRoot) return "파 들어갈 대상 벽이 이미 없음";
            if (cell.HasWall && cell.HasImmune) return AIMapWhy.ImmuneWallReason;
            bool allowTrappedEdge = AIBrain.MoveTrappedEdgeKey(c.key);
            bool allowTrappedPlaced = AIBrain.MoveTrappedOpenKey(c.key);
            bool isPlaced = cell.HasWall && !allowTrappedPlaced
                && AIWallData.TryGet(server, cell.Wall.tileset, out _, out _, out ObjectID obj)
                && AIWayLayer.PlacedWallCloser(server, player)(c.tile, obj);
            bool isProtWall = cell.HasWall && !allowTrappedEdge && AIEdge.IsProtectedWall(c.tile);
            bool isProtRoot = !cell.HasWall && cell.HasRoot && !allowTrappedEdge && AIEdge.IsProtectedRoot(c.tile);
            return AIBaseGuard.DigStaleReason(cell.HasWall, cell.HasRoot, isPlaced, isProtWall, isProtRoot, allowTrappedEdge, allowTrappedPlaced);
        }
        return null;
    }
}
