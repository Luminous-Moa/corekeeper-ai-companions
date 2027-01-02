// AIBrain candidate generator, gather: walls, ores, breakables, roots, remembered ores, items (moved unchanged from AIBrain.Candidates.cs by the scene-replay S0 split, 설계 3판 8.2).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBrain
{
    private sealed partial class CandBuild
    {
        public void Walls()
        {
            // walls in view        // walls in view: direct mining when a standing tile is reachable; goal ore without a reachable stand -> dig
            var match = new List<(float d, AICandidate c)>();
            var other = new List<(float d, AICandidate c)>();
            digOre = new List<(float d, int2 p, ObjectID what, bool goal, bool main, bool isOre)>();
            var extraWall = new HashSet<string>(StringComparer.Ordinal);
            try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (!x.Filled) extraWall.Add(x.Item); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("brain: extra goals for walls failed", e); }
            Func<int2, ObjectID, bool> placedWall = null;
            try { placedWall = AIWayLayer.PlacedWallCloser(server, player); } catch { }
            bool riding = AIBoat.IsRiding(server, player);
            var boatTile = AIBody.TileOf(o.pos);
            foreach (var w in o.wallTiles)
            {
                if (!AIWallData.TryGet(server, w.tileset, out int hp, out int red, out ObjectID obj)) continue;
                if (placedWall != null && placedWall(w.p, obj)) continue;
                if (AIEdge.IsProtectedGatherWall(w.p)) continue;
                ObjectID ore = ObjectID.None;
                if (w.ore) TryOreObject(server, w.oreTileset, out ore);
                float d = math.distance(o.pos.xz, (float2)w.p);
                bool objMatch = gatherOre && wanted.Contains(obj);
                bool oreMatch = gatherOre && ore != ObjectID.None && wanted.Contains(ore);
                bool isMatch = objMatch || oreMatch;
                if (w.immune)
                {
                    if (isMatch && !blocks.Exists(b => b.StartsWith("보이는 목표 품목 벽") && b.Contains("피해 면역")))
                        blocks.Add($"보이는 목표 품목 벽 {obj}{(ore != ObjectID.None ? "+" + ore : "")} ({w.p.x},{w.p.y}): {AIMapWhy.ImmuneWallReason}");
                    continue;
                }
                bool shore = riding && math.abs(w.p.x - boatTile.x) + math.abs(w.p.y - boatTile.y) == 1
                    && AIBoat.IsNavigableWaterTile(tr, boatTile);
                if (riding ? !shore : !StandReachable(w.p))
                {
                    bool extraObj = extraWall.Contains(obj.ToString());
                    bool extraOre = ore != ObjectID.None && extraWall.Contains(ore.ToString());
                    bool extraMatch = extraObj || extraOre;
                    ObjectID what = AIFieldChoices.PickWallTarget(obj, ore, ore != ObjectID.None, objMatch, oreMatch, extraObj, extraOre, out bool isOre);
                    digOre.Add((d, w.p, what, isMatch || extraMatch, isMatch, isOre));
                    continue;
                }
                string k = $"mine:{w.p.x},{w.p.y}";
                if (k == curKey) continue;
                if (((objMatch && obj == wantedFirst) || (oreMatch && ore == wantedFirst)) && est <= red) toolRed = MinRed(toolRed, red);
                if (isMatch && est <= red && !blocks.Exists(b => b.StartsWith("보이는 목표 품목 벽")))
                    blocks.Add($"보이는 목표 품목 벽 {obj}{(ore != ObjectID.None ? "+" + ore : "")} ({w.p.x},{w.p.y}): 도구 부족(추정 피해 {est} ≤ 감소 {red}, {estNote})");
                bool explosive = AIWallData.IsExplosive(server, obj);
                var c = new AICandidate { kind = "mine", key = k, tile = w.p, progress = isMatch && est > red, explosiveWall = explosive, toolShort = est <= red };
                (isMatch ? match : other).Add((d, c));
            }
            match.Sort((a, b) => a.d.CompareTo(b.d));
            other.Sort((a, b) => a.d.CompareTo(b.d));
            for (int i = 0; i < match.Count; i++) lMine.Add(match[i].c);
            // explore goal: no "mine some other wall" filler (user decision 2026-11-04; nothing to explore ends the goal)
            for (int i = 0; i < other.Count; i++) lOther.Add(other[i].c);
        }

        public IEnumerable<int> DigOreSteps()
        {
            digOre.Sort((a, b) => a.d.CompareTo(b.d));
            foreach (var t in digOre)
            {
                string k = $"dig:{t.p.x},{t.p.y}";
                if (k == curKey) continue;
                // 재실기 고칠 것 2 (Wood 목표에서 "보이는 목표 광석 WallDirtBlock" 24번): only a goal item's wall is a goal dig target
                // ("보이는 채집 대상 X", counted as a goal way); another wall is "보이는 벽 X(목표 품목 아님)" and never a goal way
                string label = t.goal ? $"보이는 채집 대상 {t.what}" : $"보이는 벽 {t.what}";
                // 재실기 확인 작은 것: the header by kind (ore / wall) and goal (main step / secondary goal)
                string kindWord = t.isOre ? "광석" : "벽";
                string goalWord = t.main ? $"보이는 목표 {kindWord}" : t.goal ? $"보이는 보조 목표 {kindWord}" : "";
                DeferRoute(new DeferredRoute { Key = k, Target = t.p, Label = label, Goal = t.goal, Main = t.main, GoalWord = goalWord }, $"{label} ({t.p.x},{t.p.y})");
                yield return 0;
            }
            yield return 0;
        }

        // The planned way of a registered target: its dig choice, or (plan null) its blocked line and the tool the goal lacks
        private void CompleteRoute(DeferredRoute route, TunnelPlan plan, string why)
        {
            string k = route.Key, label = route.Label; var p = route.Target;
            if (Goal.kind == GoalKind.Gather && (route.Main || route.Remembered && route.Ore.ore == wantedFirst)
                && AITunnel.LastBlockKind == AITunnelSearch.PlanBlockKind.SeaNeedsBoat)
            {
                AIBoat.NoteBlock(p);
                plan = null;
            }
            if (route.Remembered)
            {
                var o = route.Ore;
                bool warpApproachCandidate = AIFieldChoices.StepGathers(Goal.kind) && route.Goal
                    && AIWarpRuntime.HasAdvantageousWarp(server, player, p, plan, plan == null);
                if (plan == null && !warpApproachCandidate) { blocks.Add($"기억한 광석 ({p.x},{p.y}): {why}"); if (gatherOre && o.ore == wantedFirst && why.Contains("도구 부족") && AITunnel.LastToolShortRed > 0) toolRed = MinRed(toolRed, AITunnel.LastToolShortRed); return; }
                lRemember.Add(new AICandidate { kind = "dig", key = k, tile = p, digWall = true, targetLabel = label, itemId = o.ore, progress = gatherOre && wanted.Contains(o.ore),
                    seenAgo = AIMemory.Ago(o.seenUnix) });
                return;
            }
            if (plan == null) { blocks.Add($"{(route.Goal ? route.GoalWord : "보이는 벽(목표 품목 아님)")} ({p.x},{p.y}): {why}"); if (route.Main && why.Contains("도구 부족") && AITunnel.LastToolShortRed > 0) toolRed = MinRed(toolRed, AITunnel.LastToolShortRed); return; }
            lDig.Add(new AICandidate { kind = "dig", key = k, tile = p, digWall = true, targetLabel = label, progress = route.Main });
        }

        public IEnumerable<int> BreakablesSteps()
        {
            // breakable objects that may give a wanted material: learned drops (BreakSkill.Drops) include it, or (not yet
            // learned) a wooden object while wood is wanted, or a visible food source (ripe plant, food growing on the ground,
            // AIFoodSource) that gives the wanted item or, while hungry with no food in the bag, any hunger food
            if (true)
            {
                var em0 = server.EntityManager;
                var brk = new List<(float d, Entity e, ObjectID id, float3 p, int hp, bool prog, List<ObjectID> gives, bool hunger)>();
                using (AIFrameProf.S("cand.brk.scan"))   // 모드성능2 R0: the world scan of the breakables (no yield inside)
                using (var q = em0.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
                using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    var drillSaid = new HashSet<ObjectID>();   // 첫채집: the ore boulder note once a kind per build
                    foreach (var e in ents)
                    {
                        if (e == player || em0.HasComponent<PlayerGhost>(e) || em0.HasComponent<EnemyCD>(e) || em0.HasComponent<TileCD>(e) || em0.HasComponent<PickUpItemCD>(e)) continue;
                        if (em0.HasComponent<BoatCD>(e)) continue;
                        bool isGrave = em0.HasComponent<PlayerGraveCD>(e);
                        // 모드성능2 R1 P2 (design-2.md 3-①): the view first — every test below is a read joined by "and", so one out of
                        // view is left out as before, without its drop text, name test and food facts (a world scan of strings)
                        float3 p = em0.GetComponentData<LocalTransform>(e).Position;
                        if (!AIVision.CanSee(o.pos, p.xz)) continue;
                        // Earlier no-damage observations remain available for comparison.
                        var id = em0.GetComponentData<ObjectDataCD>(e).objectID;
                        bool graveAsked = isGrave && gatherGoalItem != ObjectID.None && gatherGoalItem == id;
                        if (isGrave && !graveAsked) continue;
                        bool learned = !isGrave && AIDrops.Known((int)id);
                        // 첫채집 (user 2026-11-27, work/2026-11/2026-11-27-첫채집-설계.md 2-1 ①②, Q1): a rare find the host keeps to break himself
                        // (AIRareFinds.TellOnly: giant mushroom, amber and crystal meteor boulders, the ore boulders) is not chosen by the AI on its own —
                        // neither a break nor the dig to it (the dig options come from this list) — unless what a goal wants (wanted: a gather item, a craft /
                        // preparation / smelt material; 재검수 N1, user 2026-11-27: whoever set the goal, the host or the upper LLM) is that object itself, the
                        // item it gives (AIRareKinds.TellGive) or another name of it (TellAlso: AmberLarva for the amber boulder, 재검수 N2). A learned drop does not
                        // open it (검수 차단 1 좁힘: "버섯 캐 와" never opens a giant mushroom). A dug way still breaks one in passing (told: AIPlanner.FindGot).
                        bool tellOnly = AIRareKinds.TellOnly(id);
                        ObjectID tellGive = tellOnly ? AIRareKinds.TellGive(id) : ObjectID.None, tellAlso = tellOnly ? AIRareKinds.TellAlso(id) : ObjectID.None, tellOre = tellOnly ? AIRareKinds.OreOf(id) : ObjectID.None;
                        bool tellAsked = tellOnly && gatherOre && (wanted.Contains(id) || (tellGive != ObjectID.None && wanted.Contains(tellGive)) || (tellAlso != ObjectID.None && wanted.Contains(tellAlso)));
                        // an ore boulder a goal wants (itself or its ore, 검수 사소 1): its damage reduction keeps every pick and weapon out — said
                        // once a kind (a drill gets through; the same ore's walls are mined as before), never offered
                        if (tellOre != ObjectID.None && gatherOre && (tellAsked || wanted.Contains(tellOre))) { if (drillSaid.Add(id)) blocks.Add($"{id} ({math.round(p.x)},{math.round(p.z)}): 곡괭이·무기로는 피해가 들어가지 않는 바위 — 드릴이 필요(같은 광석의 벽은 따로 캠)"); continue; }
                        if (tellOnly && !tellAsked) continue;
                        // 첫채집 1: the grind materials (sea shell, scarab wingcover, ancient feather) give themselves; no destructible mark, so they are
                        // let through here and hit with a pick or bare hands (BreakSkill, a melee weapon passes over them)
                        bool pickFarm = AIRareKinds.PickFarm(id);
                        // only things the game marks as destructible (crates etc.) or roots — never a placed station
                        // (a WoodenWorkBench was offered as a "wooden object" once, ai2 run craft18)
                        if (em0.HasBuffer<CanCraftObjectsBuffer>(e)) continue;
                        bool woody = (id.ToString().StartsWith("Wooden") && em0.HasComponent<DestructibleObjectCD>(e)) || em0.HasComponent<RootCD>(e);
                        var fs = AIFoodSource.Of(server, e, id);
                        // a crop on dug-up ground still growing (the seed stage too) is left to grow, whoever planted it (a dirt goal broke
                        // two HeartBerryPlants through a polluted learned drop, ai2 2026-11-04 E7); ripe ones are the shared field's harvest
                        if (AIFarmPlotBook.FieldUnripe(server, e)) continue;
                        // A wild unripe plant remains an option; the missing harvest is a fact, not a goal-dependent exclusion.
                        bool forGoal = isGrave
                            ? graveAsked
                            : ((!(fs.plant && !fs.ripe) && gatherOre && (learned ? wanted.Exists(w => AIDrops.GivesLikely((int)id, w)) : (wanted.Contains(ObjectID.Wood) && woody)))
                                || (gatherOre && ((pickFarm && wanted.Contains(id)) || tellAsked)));   // 첫채집: itself wanted / the host's order
                        bool foodGoal = !isGrave && !(fs.plant && !fs.ripe) && fs.food != ObjectID.None && wanted.Contains(fs.food);
                        bool foodHunger = !isGrave && fs.food != ObjectID.None && foodNeed;
                        if (!forGoal && !foodGoal && !foodHunger && !learned && !woody && !fs.plant && fs.food == ObjectID.None && !pickFarm && !em0.HasComponent<DestructibleObjectCD>(e)) continue;
                        int hp = em0.GetComponentData<HealthCD>(e).health;
                        if (hp <= 0) continue;
                        if (graveAsked) nonExploreVisible = true;
                        // 사실 수정 2026-11-09 (재실기 #127 "CopperOreBoulder 체력 12960480"): the game marks objects no hit can
                        // damage with a damage reduction no weapon or pick reaches (ore boulders: 99999999); "부수기" there has no
                        // effect, so it is not offered
                        if (em0.HasComponent<DamageReductionCD>(e) && AIPathBreak.Unbreakable(em0.GetComponentData<DamageReductionCD>(e).reduction)) continue;
                        // review 막음-2: what it yields (learned drops; the wood of a woody object not yet broken; the food of a ripe source)
                        var gives = learned ? AIDrops.Likely((int)id) : new List<ObjectID>();   // D10: a rare drop does not make it goal gathering
                        if (!learned && woody && !gives.Contains(ObjectID.Wood)) gives.Add(ObjectID.Wood);
                        if (!learned && pickFarm && !gives.Contains(id)) gives.Add(id);   // 첫채집: it gives itself
                        if (graveAsked && !gives.Contains(id)) gives.Add(id);
                        if (!learned && tellAsked) { var tg = tellGive != ObjectID.None ? tellGive : id; if (!gives.Contains(tg)) gives.Add(tg); }
                        if (fs.food != ObjectID.None && !(fs.plant && !fs.ripe) && !gives.Contains(fs.food)) gives.Add(fs.food);
                        brk.Add((math.distance(o.pos.xz, p.xz), e, id, p, hp, forGoal || foodGoal, gives, foodHunger && !(fs.plant && !fs.ripe)));
                    }
                }
                brk.Sort((a, b) => a.d.CompareTo(b.d));
                Func<int2, ObjectID, bool> placedWall = null;
                try { placedWall = AIWayLayer.PlacedWallCloser(server, player); } catch { }
                for (int i = 0; i < brk.Count; i++)
                {
                    var b = brk[i];
                    if ("break:" + b.e.Index == curKey) continue;
                    int2 bt = AIBody.TileOf(b.p);
                    bool bOpen = Reachable(bt) || StandReachable(bt);
                    if (!bOpen)
                    {
                        TunnelPlan plan = null; int2 side = bt; bool bestStandable = false; bool doorBreak = false;
                        foreach (var dlt in new[] { new int2(0, 1), new int2(0, -1), new int2(1, 0), new int2(-1, 0) })
                        {
                            int2 s = bt + dlt;
                            foreach (var step in PreparePlan(server, player, s)) yield return step;
                            foreach (var step in AheadOpen(s)) yield return step;
                            var pl = PlanC(server, player, s, out string pwhy);
                            var ow = OpenPlanC(server, player, s, out _);
                            bool openComplete = ow != null && !ow.partial && ow.Open;
                            bool breaksPlaced = false;
                            if (pl != null && placedWall != null)
                                foreach (var w in pl.walls)
                                    if (!pl.breaks.ContainsKey(w.p) && placedWall(w.p, w.obj)) { breaksPlaced = true; break; }
                            if (breaksPlaced)
                            {
                                if (openComplete && (long)ow.TotalEst - pl.TotalEst <= DigFillRules.LongerTiles) { doorBreak = true; break; }
                            }
                            else
                            {
                                if (pl != null && pl.walls.Count == 0 && openComplete) { doorBreak = true; break; }
                                if (pl == null || !pl.usesBoat && pl.walls.Count == 0 || BreaksBesideOpenWay(server, player, s, pl)) continue;
                            }
                            if (pl == null || !pl.usesBoat && pl.walls.Count == 0) continue;
                            bool standable = !tr.HasWall(s, out _, out _, out _) && tr.Walkable(s) && (objB == null || !objB.Contains(s));
                            if (plan == null || (standable && !bestStandable) || (standable == bestStandable && pl.walls.Count < plan.walls.Count))
                            {
                                plan = pl; side = s; bestStandable = standable;
                            }
                        }
                        if (!doorBreak)
                        {
                            if (plan != null && !lDig.Exists(x => x.key == $"dig:{side.x},{side.y}"))
                            {
                                lDig.Add(new AICandidate { kind = "dig", key = $"dig:{side.x},{side.y}", tile = side, digWall = false, digArrive = 0.5f, digOpenEnough = false, targetLabel = $"{b.id}", progress = b.prog, gives = b.gives, hungerFood = b.hunger });
                                // The open plan of the chosen side is asked again here: a plan ask sets AITunnel.LastToolShortRed / LastBlockKind / LastUnseenBlocked on a cache hit too.
                                if (plan.breaks.Count > 0) OpenPlanC(server, player, side, out _);
                            }
                            continue;
                        }
                    }
                    lMine.Add(new AICandidate { kind = "break", key = "break:" + b.e.Index, entity = b.e, tile = bt, targetLabel = b.id.ToString(), progress = b.prog, gives = b.gives, hungerFood = b.hunger,
                        pickHand = AIRareKinds.PickFarm(b.id) });   // 첫채집: hit with a pick / bare hands
                }
            }
            yield return 0;
        }

        public void Roots()
        {
            // Big roots in view while wood is wanted.
            if (true)
            {
                var trr = new AITileReader(server);
                var roots = new List<(float d, int2 t)>();
                var view = AIVision.ViewRect(o.pos, o.half);
                for (int x = view.X0; x <= view.X1; x++) for (int y = view.Y0; y <= view.Y1; y++)
                {
                    int2 t = new int2(x, y);
                    if (!AIVision.CanSee(o.pos, (float2)t) || !RootSkill.IsRoot(trr, t)) continue;
                    if (AIEdge.IsProtectedRoot(t)) continue;
                    roots.Add((math.distance(o.pos.xz, (float2)t), t));
                }
                roots.Sort((a, b) => a.d.CompareTo(b.d));
                foreach (var r in roots)
                {
                    string k = $"root:{r.t.x},{r.t.y}";
                    // 이동 문 고침 M1b (R1-3b): a root behind a closed door the walk may pass (PassDoorTile) is offered too — DoorReachable, asked only for a root the shared reach missed
                    if (k == curKey || !(Reachable(r.t) || StandReachable(r.t) || DoorReachable(r.t))) continue;
                    lMine.Add(new AICandidate { kind = "root", key = k, tile = r.t, progress = gatherOre && wanted.Contains(ObjectID.Wood),
                        gives = AIDrops.Known(AIDrops.RootSource) ? AIDrops.Likely(AIDrops.RootSource) : new List<ObjectID> { ObjectID.Wood } });   // review 막음-2; D10: likely drops only
                }
            }
        }

        public void NaturalFloors()
        {
            if (o.naturalFloorTiles == null || o.naturalFloorTiles.Count == 0) return;
            var map = AIHoeFloor.ReadTileMap(server);
            bool hasHoe = AIHoeFloor.BestHoe(server, player, out _, out _, out int maxSize, out bool resizable);
            var floors = new List<(float d, int2 p, TileType type, int tileset, ObjectID obj)>(o.naturalFloorTiles.Count);
            for (int i = 0; i < o.naturalFloorTiles.Count; i++)
            {
                var nf = o.naturalFloorTiles[i];
                if (nf.immune) continue;
                if (!AIHoeFloor.TryNaturalFloorObject(server, nf.type, nf.tileset, out ObjectID obj, map)) continue;
                floors.Add((math.distance(o.pos.xz, (float2)nf.p), nf.p, nf.type, nf.tileset, obj));
            }
            if (floors.Count == 0) return;
            floors.Sort((a, b) => a.d.CompareTo(b.d));

            AIHoeFloor.HoeRegion region = null;
            if (hasHoe)
            {
                int2 minT = floors[0].p, maxT = floors[0].p;
                for (int i = 1; i < floors.Count; i++) { minT = math.min(minT, floors[i].p); maxT = math.max(maxT, floors[i].p); }
                region = AIHoeFloor.ReadRegion(server, player, minT, maxT, maxSize);
            }

            bool notedMissingHoe = false;
            for (int i = 0; i < floors.Count; i++)
            {
                var f = floors[i];
                bool isMatch = gatherOre && wanted.Contains(f.obj);
                if (isMatch && !hasHoe)
                {
                    hoeShort = true;
                    if (!notedMissingHoe) { notedMissingHoe = true; blocks.Add("자연 바닥 채집: 괭이 없음"); }
                }
                string k = $"hoe_tile:{f.p.x},{f.p.y}";
                if (k == curKey) continue;
                bool canReach = Reachable(f.p) || StandReachable(f.p) || DoorReachable(f.p);
                bool workable = !hasHoe;
                if (hasHoe && canReach)
                {
                    var choice = AIHoeFloor.ChooseAt(region, f.p, maxSize, resizable, new HoeFloorPressCtx { FilterItemId = (int)f.obj, MaxGain = -1, InArea = null });
                    workable = choice.Found;
                }
                if (canReach && workable)
                {
                    var cand = new AICandidate
                    {
                        kind = "hoe_tile",
                        key = k,
                        tile = f.p,
                        itemId = f.obj,
                        itemCount = 1,
                        tileType = (int)f.type,
                        tileset = f.tileset,
                        progress = isMatch && hasHoe,
                        toolShort = !hasHoe,
                        targetLabel = f.obj.ToString(),
                        gives = new List<ObjectID> { f.obj },
                    };
                    (isMatch ? lMine : lOther).Add(cand);
                }
                else
                {
                    query.Add(k, "gather", f.obj.ToString(), f.p.x, f.p.y, f.obj.ToString(), null, "hoe_tile", new[] { f.obj.ToString() }, !hasHoe);
                }
            }
        }

        public IEnumerable<int> RememberedOresSteps()
        {
            // Every ore in this character's own memory remains a choice; goal matching only marks progress.
            // 2026-11-08 목표 계층 2단계: the nearest DirectGoalOres remembered ores of the step's items or an unfilled secondary
            // goal are direct choices (their route is planned now, like a visible target); the rest stay in the gather/move
            // list. Three keeps the extra route planning per build small (one plan is ~5-10 ms, sliced by PreparePlan).
            {
                var extraItems = new HashSet<string>(StringComparer.Ordinal);
                try { foreach (var x in AIPlanner.ExtraGoalsNow(server, player)) if (!x.Filled) extraItems.Add(x.Item); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("brain: extra goals failed", e); }
                int direct = 0, attempts = 0;
                int moreAttempts = AIBrain.GatherScriptInCharge ? DirectGoalOres * 2 : 0;   // 채집 스크립트 (실기 1 B1)
                // re-review a (2026-11-08): one direct route per vein, a vein being the connected group of remembered tiles of
                // one ore (AIGatheringRules.Components, diagonals touch); a failed nearest route lets the next tile of the same
                // vein try (attempts bounded to twice the direct count)
                List<(int2 p, AIMemory.Ore o)> ores;
                using (AIFrameProf.S("cand.mem.list")) ores = AIMemory.RememberedOres(o.pos, ObjectID.None, 0);   // nearest first   // 모드성능2 R0: the list and the veins apart
                int[] veins;   // the vein of each ore
                using (AIFrameProf.S("cand.mem.veins")) veins = AIGatheringRules.ComponentIds(ores, v => (int)v.o.ore, v => v.p.x, v => v.p.y);
                var veinDone = new HashSet<int>();
                for (int oi = 0; oi < ores.Count; oi++)
                {
                    var r = ores[oi];
                    var words = AIMemory.WordsOf(r.p, r.o.ore);
                    string k = words.Key;
                    if (k == curKey) continue;
                    var route = new DeferredRoute { Key = k, Target = r.p, Label = words.Target, Remembered = true, Ore = r.o };
                    bool goalOre = wanted.Contains(r.o.ore) || extraItems.Contains(words.Item);
                    // review 작은 것 4 (2026-11-08): direct routes only for a gather / craft step (follow, explore and others keep
                    // remembered ores in the list), and one per vein: an ore next to one already made direct is the same walk
                    route.Goal = goalOre;
                    bool stepUsesOres = AIFieldChoices.StepGathers(Goal.kind);   // D6: a smelt put short of ore too
                    int vein = veins[oi];
                    bool veinTaken = veinDone.Contains(vein);
                    // 채집 스크립트 (실기 1 B1): while the script decides, an ore whose way was not found from about here (or a far walk's
                    // stop) is not tried again (the tries go to the next ones) — the member's failure memory (AIWayLayer.Memory)
                    if (stepUsesOres && goalOre && !veinTaken && direct < DirectGoalOres && attempts < DirectGoalOres * 2 + moreAttempts && (!(AIBrain.GatherScriptInCharge && AIWayLayer.Memory.PlanNoneOut(r.p, alsoTrip: true))
                        || AIWarpRuntime.HasAdvantageousWarp(server, player, r.p, true)))
                    {
                        attempts++;
                        foreach (var step in PreparePlan(server, player, r.p)) yield return step;
                        var p = PlanC(server, player, r.p, out string pwhy);
                        var says = AIWayLayer.Memory.PlanResult(r.p, p, k, ref pwhy);
                        if (says == WayPlanSays.None) p = null;   // a pocket's first leg is no way
                        if (p != null) { direct++; veinDone.Add(vein); }
                        CompleteRoute(route, p, pwhy);   // a failed route is a block note; the vein's next tile may still try
                        AIWayLayer.Memory.Planned(r.p, says, pwhy, k);
                    }
                    else DeferRoute(route, words.Label, pending: !veinTaken);
                    yield return 0;
                }
            }
            yield return 0;
        }

        public IEnumerable<int> ItemsSteps()
        {
            // Keep every observed executable pickup, including distinct walled-in targets.
            foodPicks = new HashSet<AICandidate>();   // hunger food on the ground while the bag has none
            bool riding = AIBoat.IsRiding(server, player);
            var giveObs = server.GetExistingSystemManaged<InventoryDeliverySourceObservationSystem>();
            for (int i = 0; i < o.items.Count; i++)
            {
                var it = o.items[i];
                if (nonExploreGoal && it.id == gatherGoalItem) nonExploreVisible = true;
                int2 t = AIBody.TileOf(it.pos);
                bool isMatch = gatherOre && wanted.Contains(it.id);
                if (AIBasePlan.MoveDropAt(t, it.id)) continue;   // 기지 설계 ②단계 N8 (4.6): a moved object dropped by its move — left to that move's search
                Entity dropEnt = i < o.itemEntities.Count ? o.itemEntities[i] : Entity.Null;
                if (AIHubPolicyGame.ShouldSkipExpeditionItem(server, AIAgent.Cur, player, o.pos, it.pos, dropEnt, it.id, o.hunger, wanted, giveObs))
                    continue;
                // the bag cannot take it (no empty slot, no stack of it): the body cannot pick it up — not offered, said once
                if (!AIBody.BagHasRoomFor(server, player, it.id))
                {
                    if (!blocks.Exists(b => b.StartsWith("떨어진 물건 줍기"))) blocks.Add($"떨어진 물건 줍기: 가방(손 칸 포함)에 빈 칸이 없고 쌓을 같은 물건도 없어 주울 수 없음({it.id} 등, 가방을 비우면 됨)");
                    continue;
                }
                if (riding ? AIBoat.IsNavigableWaterTile(tr, t) : Reachable(t) || it.dist < 1.5f)
                {
                    string k = $"goto:{t.x},{t.y}";
                    if (k == curKey) continue;
                    // Distinguish automatic pickup from an item that requires a walk.
                    float pr = o.pickupDistance > 0.1f ? o.pickupDistance : 1.4f;
                    bool hungerFood = foodNeed && AIFood.HungerAdd(server, it.id, 0) > 0;
                    var pc = new AICandidate { kind = "pickup", key = k, tile = t, itemId = it.id, itemCount = it.amount, progress = isMatch, comesByItself = it.pull != 0 || it.dist <= pr };
                    lItem.Add(pc);
                    if (hungerFood) foodPicks.Add(pc);
                }
                else
                {
                    foreach (var step in PreparePlan(server, player, t)) yield return step;
                    var plan = PlanC(server, player, t, out string why);
                    if (isMatch && it.id == gatherGoalItem && AITunnel.LastBlockKind == AITunnelSearch.PlanBlockKind.SeaNeedsBoat)
                    { AIBoat.NoteBlock(t); continue; }
                    if (plan != null && plan.walls.Count > 0) foreach (var step in AheadBesides(t, plan)) yield return step;
                    if (plan?.usesBoat != true)
                    {
                        if (plan == null || plan.Open || BreaksBesideOpenWay(server, player, t, plan)) continue;   // 검수 F1: an open known route ("열린 길 없음" would be false) · crossfill2 (사용자 결정 2026-11-25 "줍기도 메우면서 가는게 빠르면"): a way that fills (cheaper than any way round: the plan's cost) is a dig choice — off: fills are none, as before
                    }
                    // The open plan to the item is asked here (a way that breaks or only fills): a plan ask sets AITunnel.LastToolShortRed / LastBlockKind / LastUnseenBlocked on a cache hit too.
                    if (plan.usesBoat) OpenPlanC(server, player, t, out _);
                    else if (plan.breaks.Count > 0 || (plan.walls.Count == 0 && plan.fills.Count > 0)) OpenPlanC(server, player, t, out _);
                    lDig.Add(new AICandidate { kind = "dig", key = $"dig:{t.x},{t.y}", tile = t, targetLabel = $"아이템 {it.id}", progress = isMatch });
                }
            }
            lItem = AIPickupOptions.Select(lItem, c => c.progress, foodPicks.Contains,
                c => c.comesByItself, c => c.key, Doable, false);
            foodPicks.IntersectWith(lItem);
            yield return 0;
        }
    }
}
