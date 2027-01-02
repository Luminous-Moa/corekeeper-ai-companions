// AIPlaceGoal — the upper LLM's goto and place goals (제작대-놓기, work/2026-11/2026-11-05-제작대-놓기/1-설계.md §2.1-2.6, §2.11).
// - Places: a place identifier (Core/AIPlaces) is read against what the AI remembers (base, core, own field, stations,
//   own chests and pots, ores, water) into a target: its centre, where to stand, when the AI is there, the area a
//   placing counts in. A place that is not remembered is refused with the fact.
// - goto: walk there with the dig option every "go to X" already uses (AIBrain.PlanC -> TunnelSkill: digging, own and
//   my doors on the way); done when there.
// - place with the bag empty of the item: a base facility lying round the tile it stood on is picked up first (GoDrop; the drops
//   AIFacilityBook gives), then as below. One that put a chest back picks its contents up from the ground before it ends (ContentsGoing ·
//   GoContents; how long: FacilityPile, Core/AIFacilityLines.cs) — its placing is done whatever becomes of them.
// - place: walk to the place, then the place options of AIPlaceSpot (each spot with what placing there does, the place's
//   area in the facts) — the script picks the spot; a rect / line places its tiles in order (PlaceTilesSkill).
//   Done when PlaceSkill saw the item placed in the area as many times as the goal asked (every tile of a shape holds it).
// - The report's places list and can_do.place.
using System;
using System.Collections.Generic;
using System.Text;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

// a place goal's area on the place options (AIPlaceSpot.Candidates): the facts say "반경 밖" past it
public sealed class PlaceArea { public int2 center; public float radius; public string word; }

public sealed class PlaceTarget
{
    public PlaceRef Ref;
    public string Label = "";
    public int2 Center;
    public bool RequireWarpUnlock;
    internal AIWarpWorld.Site Warp;
    public string WarpNote = "";
    public float ArriveR = 1.5f;   // "there" for goto (distance from the centre)
    public float AreaR = 5f;       // a placing counts within this of the centre (0 = anywhere: here)
    public readonly List<int2> Stands = new List<int2>();
    public List<int2> Plots;       // farm
    public List<int2> Shape;       // rect / line
    public bool ExactTile;
}

public static partial class AIPlaceGoal
{
    private sealed class State
    {
        public PlaceRef Ref;
        public float Start;
        public bool ExactTile;
        public readonly List<(ObjectID item, int2 at, float t)> Placed = new List<(ObjectID, int2, float)>();
        public int ShapeCursor;
        public PlaceNoChoiceFact LastWhy = PlaceNoChoiceFact.Empty;
        public bool LastWhyNoWay;
        public string RouteFact = "";   // 실게임 D1: the edge fact of the walk option offered last (for the stall sentence)
        public PlaceNoChoiceFact NoChoice = PlaceNoChoiceFact.Empty;    // why the last build had no place / walk choice of the goal
        public bool NoChoiceNoWay;
        // 검수 F4: tiles of a rect / line left out — refused when the goal was taken, or failed while placing — with why
        public readonly List<(int2 at, string why)> Skipped = new List<(int2, string)>();
        public readonly Dictionary<string, string> LastLog = new Dictionary<string, string>();
        // 가방상자 실기4 결함 3: the goal area's occupied tiles as last seen; the in-area "no spot" verdict (its words, the filled
        // tiles then, the target); the last walk into the area that found no way (its stands, when, from where, the words)
        public readonly AIPlaces.AreaSeen Area = new AIPlaces.AreaSeen();
        public string FullWhy = "", FullKey = ""; public int FullFilled;
        public string NoWalkAsk = ""; public PlaceNoChoiceFact NoWalkWhy = PlaceNoChoiceFact.Empty; public bool NoWalkNoWay; public float NoWalkAt; public int2 NoWalkFrom;
        // 공용생활 3 (커밋 8): the place check of this goal — the goal it was made for, when, and the skip words (null: go)
        public AIGoal ShareGoal; public float ShareAt = -100f; public string ShareSkip; public int ShareCount0;
        // 상자분류정리 K3 (3-2 · 검수 B3): the chest decision of this place goal, held with ShareSkip (chestsort.on only)
        public readonly ChestPlaceHold ChestHold = new ChestPlaceHold(); public float ChestAskAt = -100f;   // review-k34 A1 · A2: asked / renewed at most every 2 s
        // 제작쪽 실기결함 2: the base a place goal in base was set in (the base the member stood in then), for that goal's ref
        public PlaceRef BaseRef; public (string id, bool main, int x, int y) BasePin;
        // fardest 1 (Core/AIFarDest): the goto tile goal (its ref) whose tile and sides gave no walk — its walk goes into the range, arrived there
        public PlaceRef RangeRef;
        // the chests this goal put back and their contents on the ground (null: none); once those are over what is said of them with its end
        public FacilityPile Contents; public string ChestBack = "";
        public PickupState Pickup;
        // the same of a step whose plan puts another facility back next (AIPlanner.NextPutsBack), for that step: the contents wait until the last is down
        public (string plan, FacilityPile pile) Later;
        // the drop it went for last, with its line (GoDrop)
        public (FacilityDrop drop, FacilityGone line) Went;
        // 검수 중요 1·2: the range's stands as AreaGo last gave them (arrived on one of them too, the walk's own stand rule) and the point's reason
        public readonly List<(int x, int y)> RangeStands = new List<(int x, int y)>(); public string RangeWhy = "";
        public bool RequireWarpUnlock;
        public float WarpWaitAt = -1f;
        public int LastTargetRev = -1;
        public bool HasLastTarget;
        public int2 LastCenter;
        public float LastArriveR;
        public bool WalkToDirect;
        public string LastLabel = "";
        public readonly List<int2> LastStands = new List<int2>();
        public int EvalFrame = -1;
        public int EvalGoalRev = -1;
        public GoalTargetVerdict EvalVerdict;
    }
    private sealed class PickupState
    {
        public int2 Tile;
        public FacilityPile Pile = new FacilityPile();
        public Dictionary<ObjectID, int> StartBag = new Dictionary<ObjectID, int>();
        public HashSet<ObjectID> TrackItems = new HashSet<ObjectID>();
        public int Picked;
        public bool Arrived;
        public bool NoWayDone;
        public bool DoneBlocked;
    }

    private static (string id, bool main, int x, int y) PlaceBase(PlaceRef r, float3 me)
    {
        var s = S;
        return s.BaseRef != null && ReferenceEquals(s.BaseRef, r) ? s.BasePin : AIBase.StandingBase(me);
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.PlaceGoal);

    internal static IReadOnlyList<int2> LastStandsFor(int2 center)
    {
        var s = S;
        return s.HasLastTarget && s.LastTargetRev == AIGoals.GoalRevision && s.LastCenter.Equals(center)
            ? s.LastStands : null;
    }

    public static void OnGoalSet(World server, Entity player, AIGoal g, PlaceRef r)
    {
        var s = S;
        s.RequireWarpUnlock = r?.Kind == "warp" && AIWarpWorld.Find(server, new int2(r.X, r.Y), out var site)
            && site.Point.State == WarpStateKind.UnlockReady;
        s.WarpWaitAt = -1f;
        s.Ref = r; s.Start = g.startTime; s.LastWhy = PlaceNoChoiceFact.Empty; s.LastWhyNoWay = false; s.NoChoice = PlaceNoChoiceFact.Empty; s.NoChoiceNoWay = false;
        s.Placed.Clear(); s.Skipped.Clear(); s.RouteFact = ""; s.ShapeCursor = 0;
        s.Area.Clear(); s.FullWhy = s.FullKey = ""; s.FullFilled = 0; s.NoWalkAsk = ""; s.NoWalkWhy = PlaceNoChoiceFact.Empty; s.NoWalkNoWay = false;
        g.note = ""; s.Pickup = null; s.Contents = null; s.ChestBack = ""; s.Went = default;
        TakeLater(g);
        s.BaseRef = null; s.RangeRef = null; s.RangeStands.Clear(); s.RangeWhy = "";
        s.LastTargetRev = -1; s.HasLastTarget = false; s.LastCenter = default; s.LastArriveR = 0f; s.LastLabel = ""; s.LastStands.Clear();
        s.EvalFrame = -1; s.EvalGoalRev = -1; s.EvalVerdict = default;
        s.ExactTile = g.kind == GoalKind.Place && r != null && AIPlaces.IsExactTile(r.Kind, math.max(1, g.count));
        if (g.kind == GoalKind.Pickup && r != null && r.Kind == "tile")
        {
            var ps = new PickupState { Tile = new int2(r.X, r.Y) };
            string me = AIAgent.Cur?.Name ?? "";
            foreach (var sp in AIFacilityBook.OverlappingSpills(r.X, r.Y, me))
                if (sp.Items != null)
                    foreach (var name in sp.Items.Keys)
                    {
                        var id = AIFacilityBook.IdOf(name);
                        if (id != ObjectID.None) ps.TrackItems.Add(id);
                    }
            s.Pickup = ps;
            return;
        }
        if (g.kind == GoalKind.Place && r != null && r.Kind == "base")
        {
            s.BasePin = AIBase.StandingBase(AIBody.Pos(server, player)); s.BaseRef = r;
            AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: base for this place goal = {(s.BasePin.main ? $"the main base ({s.BasePin.x},{s.BasePin.y})" : $"the outpost ({s.BasePin.x},{s.BasePin.y}) it stands in")}");
        }
        else if (g.kind == GoalKind.Place && r != null && r.Kind == "here")
        {
            int2 at = AIBody.TileOf(AIBody.Pos(server, player));
            s.BasePin = (AIWorldBaseSet.MainId, AIBasePlanPlace.InMain(at), at.x, at.y);
            s.BaseRef = r;
        }
        if (r != null && r.IsShape) g.count = AIPlaces.ShapeTiles(r).Count;
        if (g.kind != GoalKind.Place || r == null) return;
        try
        {
            // 검수 F3/F4: the facts the goal is taken with — tiles that cannot take the item, a bag short of what it needs
            if (r.IsShape)
            {
                ShapePlan(server, player, g.item, ShapeList(r), out _, out var todo, s.Skipped);
                g.note = Join(AIPlaces.ShortFact(g.item.ToString(), g.startCount, g.count, true) + $" · 전체 {g.count}칸 중 현재 검사묶음 {todo.Count}칸", AIPlaces.SkippedText(SkipList(s)));
            }
            else g.note = AIPlaces.ShortFact(g.item.ToString(), g.startCount, g.count, false, g.startCount >= g.count || Resolve(server, player, r, out var gt, true) != null ? 0 : DropCount(server, g.item, gt));
            if (g.note != "") AIPlayerSpikeMod.Log($"PLACEGOAL: taken with: {g.note}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("place: goal facts failed", e); }
    }

    // 실게임2 P3: tile items that go on water (a bridge); floors and walls do not
    public static bool TileGoesOnWater(TileType t) => AIPlaces.TileGoesOnWater(t.ToString());

    private static string Join(string a, string b) => a == "" ? b : b == "" ? a : a + " · " + b;
    private static List<(int x, int y, string why)> SkipList(State s) => s.Skipped.ConvertAll(k => (k.at.x, k.at.y, k.why));
    private static bool IsSkipped(State s, int2 t) => s.Skipped.Exists(k => math.all(k.at == t));
    private static List<int2> ShapeList(PlaceRef r)
    {
        var all = AIPlaces.ShapeTiles(r); var s = S;
        bool same = s.Ref != null && AIPlaces.Format(s.Ref) == AIPlaces.Format(r);
        int start = same ? s.ShapeCursor : 0;
        if (same)
        {
            while (start < all.Count)
            {
                var p = all[start]; var t = new int2(p.x,p.y);
                if (!IsSkipped(s,t) && !s.Placed.Exists(x => math.all(x.at == t))) break;
                start++;
            }
            s.ShapeCursor = start;
        }
        // A per-evaluation processing budget, not a goal or placement limit. The original bounds/count remain intact.
        var batch = new List<int2>();
        for (long i = start; i < all.Count && i < (long)start + 128; i++) { var p = all[(int)i]; batch.Add(new int2(p.x,p.y)); }
        return batch;
    }

    // 검수 F4: a tile in the shape fails and is left out (PlaceTilesSkill); the reason goes to the stall / end sentence
    public static void NoteSkip(int2 t, string why)
    {
        var s = S;
        if (IsSkipped(s, t)) return;
        s.Skipped.Add((t, why));
        s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.TileSkipped, $"({t.x},{t.y}) {why}");
    }

    public static void NoteStop(string why)
    {
        S.LastWhy = string.IsNullOrEmpty(why) ? PlaceNoChoiceFact.Empty : new PlaceNoChoiceFact(AIBrain.Goal.kind == GoalKind.Goto, PlaceNoChoiceKind.Stopped, why);
    }

    // 실게임 D1: the walls of a dig route that open the base edge, with the edge sentences (shared with the enemy dig
    // option and the home walk)
    public static List<((int x, int y) t, string note)> DigEdge(TunnelPlan plan) =>
        !AIEdge.AnyPlanActive || plan == null
            ? new List<((int x, int y) t, string note)>()
            : AIBaseGuard.DigEdgeWalls(
                plan.walls.ConvertAll(w => (w.p.x, w.p.y, plan.breaks != null && plan.breaks.TryGetValue(w.p, out var bk) && bk.kind == PathBreak.RootTile)),
                q => AIEdge.WallFact(new int2(q.x, q.y)));
    // the option's edge sentence of a plan (검수 E1: said to be the only way when the plan needed the second pass)
    public static string EdgeText(TunnelPlan plan, List<((int x, int y) t, string note)> edge = null) =>
        plan == null ? "" : AIBaseGuard.DigEdgeText(edge ?? DigEdge(plan), 3, plan.edgeRoute, plan.firstCapped);

    // the own / my doors a dig route goes through, or null. 검수 E2: the plan's route, not a promise — the walk takes the
    // game's path search, which may find another way (the doors actually passed are logged "nav: through own door")
    public static string DoorsOn(TunnelPlan plan)
    {
        if (plan == null) return null;
        var d = new List<string>();
        foreach (var p in plan.path) if (AIEdge.IsWalkDoorTile(p)) d.Add($"({p.x},{p.y})");
        return AIPlaces.DoorsOnText(d);
    }

    // 검수 S5: a log line once per change (the place target is read again at every candidate build and end check)
    private static string RouteKey = "route";   // fardest 재검수 사소 B: the route lines' key ("route-point" while a goto with its range taken tries the point)
    public static void LogChanged(string key, string msg) => LogChangedBy(key, msg, msg);
    // 검수 H3: compare on `same` (what the line says without its times), log `msg`
    public static void LogChangedBy(string key, string same, string msg)
    {
        var s = S;
        if (s.LastLog.TryGetValue(key, out string last) && last == same) return;
        if (s.LastLog.Count > 256) s.LastLog.Clear();
        s.LastLog[key] = same;
        AIPlayerSpikeMod.Log(msg);
    }

    // 실행층 정비 ① 검수 반영 2: what the running place goal placed since it began (the ① rules' step progress)
    internal static int PlacedSinceStart(ObjectID item) { var s = S; int n = 0; foreach (var p in s.Placed) if (p.item == item && p.t >= s.Start) n++; return n; }
    // PlaceSkill saw `item` placed with its footprint corner at `at`
    public static void NotePlaced(ObjectID item, int2 at)
    {
        var s = S;
        s.Placed.Add((item, at, Time.realtimeSinceStartup));
        AIPlanner.StationIntentPlaced(item, at);   // 시설 계획 겹침: a base station my plan placed is on my row at once
    }

    // ------------------------------------------------------------------ what can be placed (§2.4)

    // One rule from the game data: an item whose ObjectInfo is a placeable prefab (objects, tiles: wall blocks, floor,
    // bridge, fence, rail; doors, torches) or a tile item or a door / gate prefab; seeds are planted by the farm goal.
    public static bool IsPlaceable(World server, ObjectID id, out string why)
    {
        why = null;
        ObjectInfo info = id == ObjectID.None ? null : PugDatabase.GetObjectInfo(id, 0);
        if (info == null) { why = $"{id}: 게임 데이터에 없는 품목"; return false; }
        if (AIFarm.IsSeed(server, id)) { why = $"{id}은(는) 씨앗 — 심기는 farm 목표"; return false; }
        if (info.objectType == ObjectType.PlaceablePrefab || info.tileType != TileType.none) return true;
        try { if (AIEdge.IsDoorItem(server, id)) return true; } catch { }
        why = $"{id}은(는) 놓는 물건이 아님(게임 데이터 objectType {info.objectType})";
        return false;
    }

    // can_do.place: the bag's placeable items as structured entries
    public static List<(ObjectID id, int count)> BagPlaceableEntries(World server, Entity player)
    {
        var res = new List<(ObjectID, int)>();
        bool inBase = false;
        if (AIBasePlan.On) try { inBase = AIBasePlanPlace.InMain(AIBody.TileOf(AIBody.Pos(server, player))); } catch { }
        AIBasePlanPlace.Refresh(server, player);
        foreach (var kv in AIBody.InventoryCounts(server, player))
            if (kv.Value > 0 && AIGraveRules.ReportListed(kv.Key.ToString()) && IsPlaceable(server, kv.Key, out _) && !(inBase && AIBasePlanPlace.PlaceStopped(server, kv.Key)) && !AIBasePlanPlace.Deferred(kv.Key)) res.Add((kv.Key, kv.Value));
        return res;
    }

    public static List<string> BagPlaceable(World server, Entity player)
        => BagPlaceableEntries(server, player).ConvertAll(e => $"{e.id}:{e.count}");

    // ------------------------------------------------------------------ places (§2.1)

    // 제작쪽 실기결함 2: place — the place of a place goal (base is the base the member stands in, AIBase.StandingBase: pinned
    // for the goal when it is set, OnGoalSet); otherwise (goto, home) base is the world's main base
    public static string Resolve(World server, Entity player, PlaceRef r, out PlaceTarget t) => Resolve(server, player, r, out t, false);
    public static string Resolve(World server, Entity player, PlaceRef r, out PlaceTarget t, bool place) => ResolveCore(server, player, r, out t, place, out _, out _);

    private static string ResolveCore(World server, Entity player, PlaceRef r, out PlaceTarget t, bool place, out bool definiteLoss, out bool seenImmune)
    {
        definiteLoss = true;
        seenImmune = false;
        t = new PlaceTarget { Ref = r };
        float3 me = AIBody.Pos(server, player);
        int2 meT = AIBody.TileOf(me);
        var tr = new AITileReader(server);
        switch (r.Kind)
        {
            case "here":
                t.Label = "지금 자리"; t.Center = meT; t.ArriveR = float.MaxValue; t.AreaR = 0f; return null;
            case "base":
            {
                var pb = place ? PlaceBase(r, me) : (id: AIWorldBaseSet.MainId, main: true, x: AIBase.BaseTile.x, y: AIBase.BaseTile.y);
                if (!pb.main)
                {
                    // 제작쪽 실기결함 2: a place in base while standing in an outpost — that outpost
                    t.Label = $"전초기지 ({pb.x},{pb.y}), 호스트가 정함"; t.Center = new int2(pb.x, pb.y); t.ArriveR = AIBase.HomeArrive; t.AreaR = 0f;
                    if (AIBase.StandNear(server, player, t.Center, out int2 os)) t.Stands.Add(os);
                    return null;
                }
                t.Label = $"기지 {AIBase.BaseText}"; t.Center = AIBase.BaseTile; t.ArriveR = AIBase.HomeArrive; t.AreaR = 0f; // base is an anchor, not an artificial permission radius
                if (AIBase.BaseStand(server, player, out int2 bs)) t.Stands.Add(bs);
                return null;
            }
            case "core":
                t.Label = "코어 구역 귀환 지점 (0,0)"; t.Center = int2.zero; t.ArriveR = AIBase.HomeArrive; t.AreaR = 5f;
                if (AIBase.StandNear(server, player, int2.zero, out int2 cs)) t.Stands.Add(cs);
                return null;
            case "farm":
            {
                var plots = AIFarm.FieldTiles(me);
                if (plots.Count == 0)
                {
                    var mainPlots = AIFarmPlotBook.Field(AIBase.BaseTile);
                    if (mainPlots.Count > 0) plots = mainPlots;
                }
                if (plots.Count == 0) return "farm — 지금 돌볼 기지의 밭이 없음(밭은 farm 목표가 기지의 밭 자리에 일굼)";
                int sx = 0, sy = 0; foreach (var p in plots) { sx += p.x; sy += p.y; }
                t.Label = $"밭 {plots.Count}칸"; t.Center = new int2((int)math.round(sx / (float)plots.Count), (int)math.round(sy / (float)plots.Count)); t.AreaR = 5f; t.Plots = plots;
                plots.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
                foreach (var p in plots) if (t.Stands.Count < 3 && tr.Walkable(p)) t.Stands.Add(p);
                return null;
            }
            case "tile":
                t.Label = $"칸 ({r.X},{r.Y})"; t.Center = new int2(r.X, r.Y); t.ArriveR = 1.5f; t.AreaR = 3f;
                if (AIBoat.WaterAt(server, player, t.Center) && (AIBoat.HasAnyBoatOption(server, player) || AIBoat.IsRiding(server, player))) t.Stands.Add(t.Center);
                else if (tr.Walkable(t.Center) && !ObjectOnTile(server, player, t.Center)) t.Stands.Add(t.Center); else SideStands(tr, me, t.Center, t.Stands);   // crossfill2 C4: a chest / station on it — the walk ends beside it
                return null;
            case "water":
            {
                var w = new int2(r.X, r.Y);
                bool known = false; foreach (var k in AIFarm.KnownWaterTiles) if (math.all(k == w)) { known = true; break; }
                if (!known && !AIFarm.IsWater(tr, w)) return $"{AIPlaces.Format(r)} — 아는 물 칸이 아님";
                t.Label = $"물 ({r.X},{r.Y})"; t.Center = w; t.ArriveR = 1.5f; t.AreaR = 3f;
                SideStands(tr, me, w, t.Stands);
                return null;
            }
            case "ore":
            {
                var at = new int2(r.X, r.Y);
                if (AIVision.CanSee(me, at))
                {
                    if (!tr.Loaded(at, out _))
                    {
                        definiteLoss = false;
                        return $"{AIPlaces.Format(r)} — 지금 보이는 칸의 지형이 아직 로딩되지 않아 상태를 확인하지 못함";
                    }
                    tr.Read(at, out var cell);
                    if (cell.HasWall && cell.HasImmune)
                    {
                        seenImmune = true;
                        return $"{AIPlaces.Format(r)} — {AIMapWhy.ImmuneWallReason}";
                    }
                    if (cell.HasWall && cell.HasOre)
                    {
                        if (!AIBrain.TryOreObject(server, cell.OreTileset, out ObjectID liveOre))
                        {
                            definiteLoss = false;
                            return $"{AIPlaces.Format(r)} — 지금 보이는 광석 벽의 종류 매핑을 읽을 수 없음";
                        }
                        if (string.Equals(liveOre.ToString(), r.Item, StringComparison.OrdinalIgnoreCase))
                        {
                            t.Label = $"광석 {liveOre} ({r.X},{r.Y})"; t.Center = at; t.ArriveR = 1.5f; t.AreaR = 3f;
                            SideStands(tr, me, at, t.Stands);
                            return null;
                        }
                    }
                    return $"{AIPlaces.Format(r)} — 지금 보이는 칸에 그 광석이 없음";
                }
                else if (AITravel.MapWhy(at) == AIMapWhy.ImmuneWall)
                {
                    return $"{AIPlaces.Format(r)} — 마지막 관측에서 게임 보호(피해 면역) 광석 벽으로 기록됨(시야 밖 미확인 — 확인하려면 인근 좌표로 이동)";
                }
                if (!AIMemory.OreAt(at, out var ore) || !string.Equals(ore.ore.ToString(), r.Item, StringComparison.OrdinalIgnoreCase))
                    return $"{AIPlaces.Format(r)} — 그 칸의 광석은 기억에 없음(다시 보았을 때 없어 잊었거나 잘못된 식별자). 아는 장소는 보고 places 참고";
                t.Label = $"광석 {ore.ore} ({r.X},{r.Y})"; t.Center = at; t.ArriveR = 1.5f; t.AreaR = 3f;
                SideStands(tr, me, at, t.Stands);
                return null;
            }
            case "boss":
            {
                var at = new int2(r.X, r.Y);
                if (!Enum.TryParse(r.Item, true, out ObjectID bid) || bid == ObjectID.None)
                    return $"{AIPlaces.Format(r)} — 모르는 보스 '{r.Item}'";
                int sameRadius = (int)AIBossMemRules.SameRadius;
                bool remembered = AIMemory.HasRememberedBossNear(bid, at, sameRadius);
                bool markerMatches;
                bool readOk;
                int2 destTile = at;
                if (AICombatBoss.IsMobileSingle((int)bid))
                {
                    markerMatches = AICombatBossRead.TryFindActiveBossMarker(server, bid, out _, out readOk);
                }
                else
                {
                    markerMatches = AICombatBossRead.TryFindActiveBossMarkerNear(server, bid, at, AIBossMemRules.SameRadius, out float3 markerPos, out readOk);
                    if (markerMatches && !remembered)
                        destTile = AIBody.TileOf(markerPos);
                }
                if (!markerMatches && !remembered)
                {
                    if (!readOk)
                    {
                        definiteLoss = false;
                        return $"{AIPlaces.Format(r)} — 보스 표식 조회에 실패해 상태를 확인하지 못함";
                    }
                    return $"{AIPlaces.Format(r)} — 그 자리의 보스는 기억에 없음(처치했거나 없어져 잊었거나 잘못된 식별자). 아는 장소는 보고 places 참고";
                }
                t.Label = $"보스 {bid} ({destTile.x},{destTile.y})"; t.Center = destTile; t.ArriveR = 10f; t.AreaR = 5f;
                if (tr.Walkable(destTile) && !ObjectOnTile(server, player, destTile)) t.Stands.Add(destTile); else SideStands(tr, me, destTile, t.Stands);
                return null;
            }
            case "warp":
            {
                if (r.Item != "WayPoint" && r.Item != "Portal" && r.Item != "AFPortal")
                    return $"{AIPlaces.Format(r)} — 워프 지점이 아닌 품목(고대 웨이포인트·포털·안테버스 포털만 가능)";
                var at = new int2(r.X, r.Y);
                if (!AIWarpWorld.Find(server, at, out var w) || w.Id.ToString() != r.Item ||
                    w.Point.State != WarpStateKind.Active && AIMemory.WarpSeen(w.Key, at) == 0)
                    return $"{AIPlaces.Format(r)} — 월드 활성 목록과 발견 기억에 없는 워프 지점";
                t.Warp = w;
                t.Center = at;
                t.Label = $"{w.Id} ({r.X},{r.Y})";
                t.RequireWarpUnlock = w.Point.State == WarpStateKind.UnlockReady || ReferenceEquals(r, S.Ref) && S.RequireWarpUnlock;
                t.ArriveR = t.RequireWarpUnlock ? AIWarpRules.UnlockStandRadius : AIWarpRules.UnlockRadius;
                if (w.Point.State == WarpStateKind.CoreLocked) t.WarpNote = "다른 워프 지점이 활성화되면 열림";
                if (w.Point.State == WarpStateKind.Charging) t.WarpNote = $"충전 중, 약 {AIWarpRules.ChargeFull - w.Amount}초 남음";
                SideStands(tr, me, at, t.Stands);
                return null;
            }
            case "station": case "chest": case "pot":
            {
                var at = new int2(r.X, r.Y);
                if (!Enum.TryParse(r.Item, true, out ObjectID id) || id == ObjectID.None) return $"{AIPlaces.Format(r)} — 모르는 품목 '{r.Item}'";
                string stKey = AIPlaces.ObjectId("station", id.ToString(), at.x, at.y);
                bool boardAlive = AIShare.Board.Stations.TryGetValue(stKey, out var bs) && bs != null
                    && string.Equals(bs.Kind, id.ToString(), StringComparison.Ordinal);
                bool hasSt = AIMemory.StationAt(at, out var st) && st.id == id;
                bool stSharedGone = hasSt && !boardAlive && AIShare.IsBaseGone(stKey, st.seenUnix);
                var potMem = AICook.KnownPotAt(at, id);
                bool potSharedGone = potMem != null && !boardAlive && AIShare.IsBaseGone(stKey, potMem.seenUnix);
                bool hasPot = potMem != null && !potSharedGone;
                bool found = boardAlive
                    || (hasSt && !stSharedGone)
                    || AIBase.KnownChests().Exists(c => math.all(c.tile == at) && c.id == id)
                    || hasPot;
                if (!found)
                    return (stSharedGone || potSharedGone)
                        ? $"{AIPlaces.Format(r)} — 동료가 기지에서 그 시설이 없음을 확인함"
                        : $"{AIPlaces.Format(r)} — 기억에 없음(지워졌거나 잘못된 식별자). 아는 장소는 보고 places 참고";
                t.Label = $"{id} ({r.X},{r.Y})"; t.Center = at; t.ArriveR = AICraft.StationRange; t.AreaR = 5f;
                foreach (var s in AICraft.StandTilesFor(server, player, new AIMemory.Station { id = id, tile = at })) if (t.Stands.Count < 3) t.Stands.Add(s);
                return null;
            }
            case "plan":
            {
                // 기지 설계 B9 (6.1 G7): a slot of the base design — its anchor; the hook takes that slot alone (AIBasePlanPlace.Options onlyId)
                var ps = AIBasePlanPlace.Slot(r.Item);
                if (ps == null) return $"{AIPlaces.Format(r)} — 기지 설계에 그 자리가 없음(설계 없음·기지 설계 꺼짐·잘못된 자리 id)";
                t.Label = $"기지 설계 자리 {ps.Id} ({ps.X},{ps.Y})"; t.Center = new int2(ps.X, ps.Y); t.ArriveR = 1.5f; t.AreaR = 0f;
                SideStands(tr, me, t.Center, t.Stands);
                return null;
            }
            case "rect": case "line":
            {
                t.Shape = ShapeList(r);
                t.Label = AIPlaces.Format(r); t.Center = t.Shape.Count > 0 ? t.Shape[0] : new int2(r.X,r.Y); t.AreaR = 0f;
                return null;
            }
        }
        return $"모르는 장소 '{AIPlaces.Format(r)}'";
    }

    private static void SideStands(AITileReader tr, float3 me, int2 c, List<int2> to)
    {
        foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            int2 n = c + d;
            if (tr.Walkable(n) && !AIFarm.IsWater(tr, n)) to.Add(n);
        }
        to.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
    }

    public static bool Arrived(World server, Entity player, PlaceTarget t, out float dist)
    {
        float3 me = AIBody.Pos(server, player);
        if (t.Ref.Kind == "warp")
        {
            if (AIWarpRuntime.BlockedByBoat(server, player)) { dist = float.MaxValue; return false; }
            dist = math.distance(me.xz, t.Warp.Point.Pos);
            return AIPlaces.WarpArrived(t.RequireWarpUnlock, t.Warp.LiveAmount(server), dist);
        }
        dist = math.distance(me.xz, (float2)t.Center);
        if (t.Ref.Kind != "water" && (AIBoat.IsTransitionActive || AIBoat.IsRiding(server, player))
            && !AIBoat.WaterAt(server, player, t.Center)) return false;
        if (t.Ref.Kind == "here") return true;
        if (t.Plots != null) { float m = float.MaxValue; foreach (var p in t.Plots) m = math.min(m, math.distance(me.xz, (float2)p)); dist = m; return m <= 2f; }
        // 검수 F1: on a stand the walk aimed at is there too (a big station's far side, a base stand out to ring 6)
        float sd = float.MaxValue;
        foreach (var st in t.Stands) sd = math.min(sd, math.distance(me.xz, (float2)st));
        // fardest 1: anywhere within the range once it is taken, or on a stand of it (검수 중요 1: a walk to an edge stand stops up to StandArrive short)
        return InRange(t) ? AIFarDest.RangeArrivedAt(dist, t.ArriveR, sd, me.x, me.z, S.RangeStands) : AIPlaces.ArrivedAt(dist, t.ArriveR, sd);
    }
    // fardest 1: this goal's range is taken (the goal's own ref: a goto check before the goal is set reads a new ref — no range)
    private static bool InRange(PlaceTarget t) => t?.Ref != null && ReferenceEquals(S.RangeRef, t.Ref);

    // close enough to place from here (the place options look SearchR tiles around the AI)
    private static bool InArea(World server, Entity player, PlaceTarget t)
    {
        float3 me = AIBody.Pos(server, player);
        if (t.Ref.Kind == "here") return true;
        if (t.Ref.Kind == "base") return Arrived(server, player, t, out _); // named anchor arrival, not a permission radius
        if (t.Plots != null) return Arrived(server, player, t, out _);
        return math.distance(me.xz, (float2)t.Center) <= t.AreaR;
    }

    // 기지 설계 B9 (design 6.1 장소별 표): the places whose base item goes on the base design's slot inside the main base — base · here ·
    // none (base) · core · farm · station: · chest: · pot: · plan:. tile: · rect: · line: · water · ore win as before (확정 Q5)
    private static bool PlanPlace(PlaceTarget t)
    {
        if (t == null || t.Shape != null || t.Ref == null) return false;
        switch (t.Ref.Kind) { case "base": case "here": case "core": case "farm": case "station": case "chest": case "pot": case "plan": return true; }
        return false;
    }

    private static bool CountsIn(PlaceTarget t, ObjectID item, int2 at)
    {
        if (t.Ref.Kind == "plan" || t.ExactTile) return math.all(at == t.Center);   // exact anchor only
        if (PlanPlace(t) && AIBasePlanPlace.PlacedInPlan(item, at)) return true;   // 기지 설계 B9: on the design's slot (the hook took it there)
        if (t.Ref.Kind == "here" || t.AreaR <= 0f) return true;
        int2 sz = AIPlaceSpot.SizeOf(item);   // 실게임 D2: the options' rule (footprint's farthest tile)
        return !AIPlaceGrid.OutsideArea(AIPlaceGrid.Farthest(at.x, at.y, sz.x, sz.y, t.Center.x, t.Center.y), t.AreaR);
    }

    private static bool BoundaryGoal(AIGoal g, PlaceTarget t)
    {
        if (!GoalSource.IsLlm(g.source) || g.maxOrder >= 0 || !AIPlaceSpot.BlocksPassage(g.item) || !AIBasePlan.HasBuildLayout) return false;
        if (AIPlanner.Cur?.Orders.Carried(g.source).Count > 0) return false;
        switch (t.Ref.Kind)
        {
            case "base": return AIBasePlanPlace.InMain(t.Center);
            case "here": return S.BaseRef == t.Ref && S.BasePin.main;
            case "core": return AIBasePlanPlace.InMain(t.Center);
        }
        return false;
    }

    // ------------------------------------------------------------------ checks (AIPlanner.CheckGoal)

    public static string CheckGoto(World server, Entity player, string where)
    {
        string form = AIPlaces.WhereForm("goto", where);
        if (form != null) return AIStepRefusal.WhereWords(form);
        AIPlaces.Parse(where, out var r, out _);
        string err = Resolve(server, player, r, out var t);
        if (err != null) { if (!string.IsNullOrEmpty(r?.Item)) AIStepRefusal.AddItem(r.Item); return AIStepRefusal.WhereWords(err); }
        if (r.Kind == "here") return AIStepRefusal.MetWords("goto here — 이미 지금 자리");
        if (Arrived(server, player, t, out float d))
        {
            if (t.WarpNote != "") return AIStepRefusal.MetWords($"{t.Label} 도착({t.WarpNote})");
            return AIStepRefusal.MetWords($"이미 {t.Label}에 있음({d:F1}칸)");
        }
        return null;
    }

    public static string CheckPlace(World server, Entity player, string item, int count, string where)
    {
        if (!AIBrain.TryItemPublic(item ?? "", out ObjectID id, out _)) return $"모르는 품목 '{item}'";
        if (!IsPlaceable(server, id, out string why)) return why;
        string form = AIPlaces.WhereForm("place", where);
        if (form != null) return AIStepRefusal.WhereWords(form);
        AIPlaces.Parse(where, out var r, out _);
        string cnt = AIPlaces.PlaceCount(r, count, out int placeCount);
        if (cnt != null) return cnt;
        AIBody.InventoryCounts(server, player).TryGetValue(id, out int have);
        string shortWhy = null;
        if (have <= 0)
        {
            shortWhy = $"가방에 {id} 없음 — {AICraft.ChainFact(server, player, id)}";
        }
        string err = Resolve(server, player, r, out var t, true);
        if (err != null) { if (!string.IsNullOrEmpty(r?.Item)) AIStepRefusal.AddItem(r.Item); return AIStepRefusal.WhereWords(err); }
        string noRoom = null;
        if (shortWhy != null)
        {
            var drops = DropsOf(server, id, t);
            if (drops.Count > 0) { shortWhy = null; if (!AIBody.BagHasRoomFor(server, player, id)) noRoom = AIFacilityLines.NoRoom(drops[0].line); }
        }
        if (r.IsShape)
        {
            // 검수 F4: a shape with no tile left to place is refused with what is on its tiles
            var sk = new List<(int2, string)>();
            ShapePlan(server, player, id, t.Shape, out int held, out var todo, sk);
            if (todo.Count == 0 && AIPlaces.ShapeCount(r) <= t.Shape.Count)
                return $"{AIPlaces.Format(r)}에 놓을 칸이 없음(이미 {id} 있는 칸 {held}개) — {AIPlaces.SkippedText(sk.ConvertAll(k => (k.Item1.x, k.Item1.y, k.Item2)))}";
        }
        if (AIPlaces.IsExactTile(r.Kind, placeCount))
        {
            float3 me = AIBody.Pos(server, player);
            int2 sz = AIPlaceSpot.SizeOf(id);
            bool allVisible = true;
            for (int fy = 0; fy < sz.y && allVisible; fy++)
                for (int fx = 0; fx < sz.x && allVisible; fx++)
                    if (!AIVision.CanSee(me, (float2)(t.Center + new int2(fx, fy)))) allVisible = false;
            if (allVisible)
            {
                string visRefusal = ExactTileVisibleRefusal(server, player, me, id, t.Center);
                if (visRefusal != null) return visRefusal;
            }
        }
        if (noRoom != null) return noRoom;
        if (shortWhy != null) { AIStepShort.Mark(); return shortWhy; }   // short only: every other check passed
        return null;
    }

    // ------------------------------------------------------------------ goal life

    private static PlaceTarget Target(World server, Entity player, out string err)
    {
        var s = S;
        var g = AIBrain.Goal;
        PlaceRef r = s.Ref;
        if (r == null && !AIPlaces.Parse(g.where, out r, out err)) return null;
        err = Resolve(server, player, r, out var t, g.kind == GoalKind.Place);
        if (err == null && t != null) t.ExactTile = s.ExactTile && t.Ref != null && t.Ref.Kind == "tile";
        return err == null ? t : null;
    }

    private static bool TryTargetRefItemValid(PlaceRef r, out ObjectID parsedId)
    {
        parsedId = ObjectID.None;
        if (r == null) return false;
        switch (r.Kind)
        {
            case "ore":
            case "station":
            case "chest":
            case "pot":
            case "boss":
                return AIBrain.TryDeclaredItemPublic(r.Item, out parsedId, out _) && parsedId != ObjectID.None;
            default:
                return true;
        }
    }

    // Evaluates the active goto target once per frame and goal revision, prioritizing arrival over target disappearance.
    public static GoalTargetVerdict EvaluateGotoTarget(World server, Entity player)
    {
        var g = AIBrain.Goal;
        if (g == null || g.kind != GoalKind.Goto) return GoalTargetVerdict.Valid();
        var s = S;
        int goalRev = AIGoals.GoalRevision;
        int frame = Time.frameCount;
        if (s.EvalFrame == frame && s.EvalGoalRev == goalRev) return s.EvalVerdict;
        if (s.LastTargetRev != goalRev)
        {
            s.LastTargetRev = goalRev;
            s.HasLastTarget = false;
            s.LastCenter = default;
            s.LastArriveR = 0f;
            s.LastLabel = "";
            s.LastStands.Clear();
        }
        PlaceRef r = s.Ref;
        string parseErr = null;
        bool parsed = r != null || AIPlaces.Parse(g.where, out r, out parseErr);
        GoalTargetVerdict v;
        if (!parsed || r == null)
        {
            v = AIPlaces.EvaluateGotoTarget(
                false, parseErr, null,
                false, null, true, false,
                false, float.MaxValue, 0, 0, "", false,
                false, float.MaxValue, float.MaxValue, 0f, "");
        }
        else
        {
            string err = ResolveCore(server, player, r, out var t, false, out bool definiteLoss, out bool seenImmune);
            bool resolved = err == null && t != null;
            float3 me = AIBody.Pos(server, player);
            bool arrivedResolved = false;
            float distResolved = float.MaxValue;
            bool rangeExtra = false;
            if (resolved)
            {
                s.HasLastTarget = true;
                s.LastCenter = t.Center;
                s.LastArriveR = t.ArriveR;
                s.LastLabel = t.Label ?? "";
                s.LastStands.Clear();
                s.LastStands.AddRange(t.Stands);
                if (t.RequireWarpUnlock) s.RequireWarpUnlock = true;
                arrivedResolved = Arrived(server, player, t, out distResolved);
                if (t.RequireWarpUnlock && distResolved <= AIWarpRules.UnlockRadius && s.WarpWaitAt < 0)
                    s.WarpWaitAt = Time.realtimeSinceStartup;
                if (distResolved > AIWarpRules.UnlockRadius) s.WarpWaitAt = -1f;
                rangeExtra = arrivedResolved && InRange(t) && distResolved > t.ArriveR;
            }
            bool itemValid = TryTargetRefItemValid(r, out ObjectID parsedId);
            if (!resolved && definiteLoss && r.Kind == "ore" && itemValid)
            {
                var oreTile = new int2(r.X, r.Y);
                if (AIVision.CanSee(me, (float2)oreTile))
                {
                    AIMemory.NoteSeenOreGone(server, oreTile, parsedId, seenImmune, me);
                }
                else if (AIMemory.WasOreSharedGone(oreTile, parsedId, out bool sharedImmune))
                {
                    err = sharedImmune
                        ? $"{AIPlaces.Format(r)} — 동료가 그 칸을 게임 보호(피해 면역) 광석 벽으로 확인해 기억에서 지움"
                        : $"{AIPlaces.Format(r)} — 동료가 그 칸에 광석이 없음을 확인해 기억에서 지움";
                }
            }
            bool useLast = s.HasLastTarget && s.LastTargetRev == goalRev;
            bool hasFallbackPos = useLast || r.HasTile;
            int2 fallbackCenter = useLast ? s.LastCenter : new int2(r.X, r.Y);
            float fallbackArriveR = useLast && s.LastArriveR > 0f
                ? s.LastArriveR
                : AIPlaces.DefaultArriveRadius(r.Kind, AICraft.StationRange, AIBase.HomeArrive);
            string fallbackLabel = useLast && !string.IsNullOrEmpty(s.LastLabel)
                ? s.LastLabel
                : AIPlaces.FallbackTargetLabel(r);
            float distToFallback = hasFallbackPos ? math.distance(me.xz, (float2)fallbackCenter) : float.MaxValue;
            float minStandDist = float.MaxValue;
            if (useLast)
                foreach (var st in s.LastStands) minStandDist = math.min(minStandDist, math.distance(me.xz, (float2)st));
            v = AIPlaces.EvaluateGotoTarget(
                parsed, parseErr, r,
                resolved, err, definiteLoss, itemValid,
                arrivedResolved, distResolved,
                resolved ? t.Center.x : 0, resolved ? t.Center.y : 0, resolved ? t.Label : "", rangeExtra,
                hasFallbackPos, distToFallback, minStandDist, fallbackArriveR, fallbackLabel,
                s.RequireWarpUnlock, resolved && r.Kind == "warp" ? t.Warp.LiveAmount(server) : -1, t?.WarpNote);
            if (resolved && s.RequireWarpUnlock)
            {
                if (v.Status == GoalTargetStatus.Arrived)
                {
                    AIWarpWorld.Unlocked(server, t.Warp);
                    s.RequireWarpUnlock = false;
                }
                else if (s.WarpWaitAt >= 0 && Time.realtimeSinceStartup - s.WarpWaitAt >= 2f)
                    v = GoalTargetVerdict.Lost($"{t.Label} 도착 후 2초 동안 워프 해금 미확인", StepWhy.WrongWhere, r.Item);
            }
            if (v.Status == GoalTargetStatus.Arrived && rangeExtra)
            {
                int2 at = AIEdge.StandTile(server, me);
                LogChanged("range-done", AIFarDest.RangeArrivedLine(t.Label, at.x, at.y, distResolved));
            }
        }
        s.EvalFrame = frame;
        s.EvalGoalRev = goalRev;
        s.EvalVerdict = v;
        return v;
    }

    internal static bool WaitingForWarpUnlock => AIBrain.Goal.kind == GoalKind.Goto
        && S.LastTargetRev == AIGoals.GoalRevision && S.RequireWarpUnlock && S.WarpWaitAt >= 0f;

    public static bool TryEndGotoTargetLost(World server, Entity player, out string why, out StepWhy stepWhy, out IReadOnlyList<string> relatedItems)
    {
        why = "";
        stepWhy = StepWhy.None;
        relatedItems = null;
        if (AIBrain.Goal == null || AIBrain.Goal.kind != GoalKind.Goto) return false;
        var v = EvaluateGotoTarget(server, player);
        if (v.Status != GoalTargetStatus.Lost) return false;
        why = v.Detail;
        stepWhy = v.Why;
        relatedItems = string.IsNullOrEmpty(v.RelatedItem) ? null : new[] { v.RelatedItem };
        return true;
    }

    public static bool GoalDone(World server, Entity player, out string text)
    {
        text = "";
        var g = AIBrain.Goal;
        if (g.kind == GoalKind.Pickup) return PickupDone(server, player, out text);
        if (g.kind == GoalKind.Goto)
        {
            var v = EvaluateGotoTarget(server, player);
            if (v.Status != GoalTargetStatus.Arrived || AIBoat.IsTransitionActive) return false;
            if (AIBoat.IsRiding(server, player) && v.HasCenter && !AIBoat.WaterAt(server, player, new int2(v.CenterX, v.CenterY))) return false;
            text = v.Detail;
            return true;
        }
        var t = Target(server, player, out _);
        if (t == null) return false;
        if (g.kind != GoalKind.Place) return false;
        if ((AIBody.Current is PlaceTilesSkill || AIBody.Current is PlaceSkill) && AIBody.Current.Status == SkillStatus.Running) return false;
        // 공용생활 3 (커밋 8): a crafting station the deciding report did not show and that sits idle in the shared base now — not placed
        string skip = ShareSkip(server, player, g, t);
        if (skip != null) { AIBasePlanPlace.Release("share check: " + skip); text = skip; return true; }   // 기지 설계 B9: the chest check (K3) or the board skipped → the held design slot let go at once
        var s = S;
        AIBody.InventoryCounts(server, player).TryGetValue(g.item, out int have);
        // 검수 F3/F4: done when nothing is left (skipped tiles not counted), or when the bag ran out after some — with
        // how many went down, how many did not, and the tiles skipped and why
        if (t.Shape != null)
        {
            var left = Remaining(server, player, g.item, t.Shape);
            left.RemoveAll(p => IsSkipped(s, p));
            // 재검수 N1: what this goal placed, not the tiles that held the item before it (those are skipped when taken)
            var at = new List<(int x, int y)>();
            foreach (var p in s.Placed) if (p.item == g.item && p.t >= s.Start) at.Add((p.at.x, p.at.y));
            int placed = 0; var distinct = new HashSet<(int,int)>();
            foreach (var p in at) if (AIPlaces.ShapeContains(t.Ref,p.x,p.y) && distinct.Add(p)) placed++;
            int total = (int)AIPlaces.ShapeCount(t.Ref);
            int outstanding = Math.Max(0,total - placed - s.Skipped.Count);
            var end = AIPlaces.EndOf(placed, outstanding, have);
            if (end != AIPlaces.PlaceEnd.Done && end != AIPlaces.PlaceEnd.Short || ContentsGoing(server, player)) return false;
            text = AIPlaces.EndText(g.item.ToString(), t.Label, end, placed, total, true, s.Skipped.Count, AIPlaces.SkippedText(SkipList(s))) + ChestBackTail();
            return true;
        }
        bool boundaryGoal = BoundaryGoal(g, t);
        int n = 0; int2 last = default;
        foreach (var p in s.Placed) if (p.item == g.item && p.t >= s.Start && (boundaryGoal || CountsIn(t, g.item, p.at))) { n++; last = p.at; }
        if (boundaryGoal)
        {
            var boundary = AIBasePlan.WallBoundary(server, player);
            if (boundary == null) return false;
            if (boundary.Complete)
            {
                string scope = boundary.HasPlan ? "본 기지 경계" : "최근 넓힌 곳 경계";
                text = $"{scope} 메우기 완료, 이번 목표에서 {n}칸 놓음 · {boundary.Describe()}";
                return true;
            }
            if (n > 0 && have <= 0)
            {
                text = $"{g.item}이(가) 떨어지기 전까지 경계 {n}칸을 막았어 · {boundary.Describe()}";
                return true;
            }
            return false;
        }
        int need = math.max(1, g.count);
        if (have <= 0 && n < need) have = DropCount(server, g.item, t);   // one still to pick up from the ground
        var e2 = AIPlaces.EndOf(n, need - n, have);
        if (e2 != AIPlaces.PlaceEnd.Done && e2 != AIPlaces.PlaceEnd.Short || ContentsGoing(server, player)) return false;
        text = AIPlaces.EndText(g.item.ToString(), t.Label, e2, n, need, false, 0, "") + $"(마지막 ({last.x},{last.y}))" + ChestBackTail();
        return true;
    }

    // 검수 F4: the tiles of a shape — already holding the item, to place, refused (the tile itself cannot take it: wall,
    // object, the spawn pad, water for an item that cannot go there, not a floor). Refused ones are added to `skipped`.
    private static void ShapePlan(World server, Entity player, ObjectID item, List<int2> shape, out int held, out List<int2> todo, List<(int2, string)> skipped)
    {
        held = 0; todo = new List<int2>();
        var tr = new AITileReader(server);
        HashSet<int2> occupied;
        try { occupied = AIObjects.OccupiedInView(server, player); } catch { occupied = new HashSet<int2>(); }
        foreach (var p in shape)
        {
            // 재검수 N1: a tile that held the item before the goal is left out with the fact (it is not this goal's placing)
            if (Holds(server, tr, item, p)) { held++; if (!skipped.Exists(k => math.all(k.Item1 == p))) skipped.Add((p, $"이미 {item} 놓여 있음")); continue; }
            string why = TileRefusal(tr, occupied, item, p);
            if (why != null) { if (!skipped.Exists(k => math.all(k.Item1 == p))) skipped.Add((p, why)); continue; }
            todo.Add(p);
        }
    }

    private static string TileRefusal(AITileReader tr, HashSet<int2> occupied, ObjectID item, int2 anchor)
    {
        int2 size = AIPlaceSpot.SizeOf(item);
        for (int fx = 0; fx < size.x; fx++)
            for (int fy = 0; fy < size.y; fy++)
            {
                int2 f = anchor + new int2(fx, fy);
                string np = AIPlaceSpot.NoPlaceText(tr, f);
                if (np != null) return np;
                if (tr.HasWall(f, out _, out _, out _)) return "이미 벽이 있음";
                if (occupied.Contains(f)) return "이미 물건이 있음";
                bool water = AIFarm.IsWater(tr, f) && !AIPlaceSpot.IsLava(tr, f);
                if (water && !AIPlaceSpot.CanGoOnWater(item)) return "물 위에는 놓을 수 없음(게임 설정)";
                if (!water && !AIPlaceSpot.CanGoOnLand(item)) return "물 위에만 놓임(물 칸이 아님)";
                if (!tr.Walkable(f) && !water) return $"걷는 칸이 아님({tr.Top(f).tileType})";
            }
        return null;
    }

    private static bool Holds(World server, AITileReader tr, ObjectID item, int2 p)
    {
        ObjectInfo info = PugDatabase.GetObjectInfo(item, 0);
        return info != null && AIPlaceSpot.IsTilemapItem(server, item)
            ? tr.Layers(p).Exists(l => l.tileType == info.tileType)
            : AIPlaceSpot.EntityOn(server, item, p, new int2(1, 1), null) != Entity.Null;
    }

    private static string ExactTileVisibleRefusal(World server, Entity player, float3 me, ObjectID item, int2 center)
    {
        if (!AllFootprintVisible(me, center, AIPlaceSpot.SizeOf(item))) return null;
        var tr = new AITileReader(server);
        if (Holds(server, tr, item, center)) return $"칸 ({center.x},{center.y})에 이미 {item} 놓여 있음";
        HashSet<int2> occupied;
        try { occupied = AIObjects.OccupiedInView(server, player); } catch { occupied = new HashSet<int2>(); }
        string tileWhy = TileRefusal(tr, occupied, item, center);
        return tileWhy != null ? $"칸 ({center.x},{center.y})에 {item} 놓을 수 없음 — {tileWhy}" : null;
    }

    // tiles of a shape that do not hold the item yet (a tile item: its layer; an object: one on the tile)
    private static List<int2> Remaining(World server, Entity player, ObjectID item, List<int2> shape, bool recordSkip = true)
    {
        var res = new List<int2>();
        var tr = new AITileReader(server);
        foreach (var p in shape)
        {
            if (!Holds(server, tr, item, p)) { res.Add(p); continue; }
            if (recordSkip && !S.Placed.Exists(k => k.item == item && math.all(k.at == p))) NoteSkip(p, $"이미 {item} 놓여 있음");
        }
        return res;
    }

    public static string StallNote(World server, Entity player)
    {
        var g = AIBrain.Goal;
        AIBody.InventoryCounts(server, player).TryGetValue(g.item, out int have);
        var s = S;
        string why = s.LastWhy == null || s.LastWhy.IsEmpty ? "진행할 후보 없음" : s.LastWhy.Detail;
        string sk = AIPlaces.SkippedText(SkipList(s));   // 검수 F4
        string rf = string.IsNullOrEmpty(s.RouteFact) || why.Contains(s.RouteFact) ? "" : " · 가는 길: " + s.RouteFact;   // 실게임 D1
        return g.kind == GoalKind.Place ? $"{why} · 가방에 {g.item} {have}개{(sk == "" ? "" : " · " + sk)}{rf}" : why + rf;
    }

    // ------------------------------------------------------------------ options for the action model

    private static bool IsDirectNamedPlace(AIGoal g, PlaceTarget t)
    {
        if (g == null || g.byCode || !g.whereExplicit || t == null) return false;
        if (t.ExactTile) return true;
        string k = t.Ref?.Kind ?? "";
        return k == "tile" || k == "rect" || k == "line" || k == "plan"
            || k == "station" || k == "chest" || k == "pot" || k == "water" || k == "ore" || k == "boss";
    }

    private static bool AllFootprintVisible(float3 me, int2 anchor, int2 size)
    {
        int sx = math.max(1, size.x), sy = math.max(1, size.y);
        for (int dx = 0; dx < sx; dx++)
            for (int dy = 0; dy < sy; dy++)
                if (!AIVision.CanSee(me, (float2)(anchor + new int2(dx, dy)))) return false;
        return true;
    }

    private static int ProbeGoRoute(World server, Entity player, PlaceTarget t, int maxTries, out string routeWhy)
    {
        routeWhy = "";
        if (t.Stands.Count == 0)
        {
            if (!AIPlaces.DigInOffered(0, false, t.ArriveR))
            {
                routeWhy = $"{t.Label} 둘레에 아는 걸을 수 있는 칸 없음";
                return -1;
            }
            var dplan = AIBrain.PlanC(server, player, t.Center, out string dwhy);
            if (AIBrain.CanUseApproachPlan(dplan)) return dplan.path.Count;
            routeWhy = AIBrain.ApproachRouteRejectWhy(dplan, dwhy);
            return -1;
        }
        for (int i = 0; i < t.Stands.Count && i < maxTries; i++)
        {
            var plan = AIBrain.PlanC(server, player, t.Stands[i], out string w);
            if (AIBrain.CanUseApproachPlan(plan)) return plan.path.Count;
            routeWhy = AIBrain.ApproachRouteRejectWhy(plan, w);
        }
        return -1;
    }

    private static int ProbeAreaGoRoute(World server, Entity player, float3 me, PlaceTarget t, bool towardCentre, out int freeStandCount, out int filledNow, out string routeWhy)
    {
        filledNow = 0;
        if (t.Ref.Kind != "tile" || t.AreaR <= 0f)
        {
            if (towardCentre) { freeStandCount = 0; routeWhy = ""; return -1; }
            freeStandCount = math.max(1, t.Stands.Count);
            return ProbeGoRoute(server, player, t, 3, out routeWhy);
        }
        var tr = new AITileReader(server);
        HashSet<int2> occ;
        try { occ = new HashSet<int2>(AIObjects.OccupiedInView(server, player)); occ.UnionWith(AIObjects.BlockedInView(server, player, out _)); } catch { occ = new HashSet<int2>(); }
        bool Ground(int2 p) => tr.Walkable(p) && !AIFarm.IsWater(tr, p);
        bool Free(int2 p) => Ground(p) && !occ.Contains(p);
        int r = (int)math.ceil(t.AreaR);
        var seen = S.Area;
        Dictionary<int2, string> known = null;
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                var p = t.Center + new int2(dx, dy);
                if (math.length(new float2(dx, dy)) > t.AreaR) continue;
                bool inView = AIVision.CanSee(me, (float2)p), occupied = occ.Contains(p);
                if (!occupied && !inView)
                {
                    if (known == null) known = RememberedObjects();
                    if (seen.Holds((p.x, p.y), out _) || known.ContainsKey(p)) { occupied = true; occ.Add(p); }
                }
                if (occupied) filledNow++;
            }
        int2 meT = AIEdge.StandTile(server, me);
        var reached = AIPlaces.AreaGoStands((meT.x, meT.y), me.x, me.z, (t.Center.x, t.Center.y), t.AreaR, (x, y) => Free(new int2(x, y)),
            (x, y) => Ground(new int2(x, y)), out _, out _, out bool fallback, out _);
        var stands = reached.ConvertAll(p => new int2(p.x, p.y));
        if (towardCentre)
        {
            float mine = math.distance(me.xz, (float2)t.Center);
            stands.RemoveAll(p => math.distance((float2)p, (float2)t.Center) >= mine - 1f);
            stands.Sort((a, b) => math.distance((float2)a, (float2)t.Center).CompareTo(math.distance((float2)b, (float2)t.Center)));
        }
        freeStandCount = stands.Count;
        if (stands.Count == 0) { routeWhy = $"{t.Label}에 설 수 있는 빈 칸 없음"; return -1; }
        var into = new PlaceTarget { Ref = t.Ref, Label = t.Label, Center = t.Center, ArriveR = t.ArriveR, AreaR = t.AreaR };
        into.Stands.AddRange(stands);
        int tries = fallback ? AIPlaces.OldWalkTries : AIPlaces.AreaWalkTries;
        return ProbeGoRoute(server, player, into, tries, out routeWhy);
    }

    // Read-only place approach probe sharing target, shape, boundary, base-plan slot, exact-tile, and area spot checks without side effects.
    internal static DestApproachProbe EvaluatePlaceApproach(World server, Entity player, AIObservation o, AIGoal g, string stickyTargetKey, int placeFails, int placeTileFailsLimit)
    {
        var probe = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Place) return probe;
        if (placeFails >= placeTileFailsLimit) return probe;
        if (S.Contents != null && S.Contents.On) return probe;   // placed: its chest's contents are picked up
        AIBody.InventoryCounts(server, player).TryGetValue(g.item, out int have);
        int savedCursor = S.ShapeCursor;
        try
        {
            var t = Target(server, player, out _);
            if (t != null && have <= 0) return ProbeDrop(server, player, g, stickyTargetKey, t, probe);
            if (t == null || t.Ref.Kind == "here") return probe;
            return EvaluatePlaceApproachCore(server, player, o, g, stickyTargetKey, t, probe);
        }
        finally { S.ShapeCursor = savedCursor; }
    }

    private static DestApproachProbe EvaluatePlaceApproachCore(World server, Entity player, AIObservation o, AIGoal g, string stickyTargetKey, PlaceTarget t, DestApproachProbe probe)
    {

        float3 me = o != null ? o.pos : AIBody.Pos(server, player);
        int2 meT = AIEdge.StandTile(server, me);
        bool directNamed = IsDirectNamedPlace(g, t);

        if (BoundaryGoal(g, t))
        {
            var boundary = AIBasePlan.WallBoundary(server, player);
            if (boundary == null || boundary.Targets.Count == 0) return probe;
            var immediate = AIPlaceSpot.Candidates(server, player, g.item, $"{g.item} 놓기", "", true,
                out _, out _, false, null, areaOnly: false, hold: null, plan: false, boundary: boundary.Targets);
            if (immediate.Count > 0)
            {
                probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                probe.CanActNow = true; probe.RouteSteps = 0; probe.WalkOnly = true;
                probe.X = immediate[0].tile.x; probe.Y = immediate[0].tile.y;
                probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = "본 기지 경계";
                probe.TargetKey = $"place:boundary:{probe.X},{probe.Y}";
                return probe;
            }
            var tr = new AITileReader(server);
            var gaps = new List<int2>(boundary.Targets);
            gaps.Sort((a, b) => math.distancesq(me.xz, (float2)a).CompareTo(math.distancesq(me.xz, (float2)b)));
            var farGaps = new List<int2>();
            var stands = new List<int2>();
            foreach (var tile in gaps)
            {
                if (math.cmax(math.abs(tile - meT)) <= AIPlaceSpot.SearchR) continue;
                farGaps.Add(tile);
                if (stands.Count < 3) SideStands(tr, me, tile, stands);
            }
            if (farGaps.Count > 0)
            {
                var route = AIApproachSearch.FirstOfThree<int2, TunnelPlan>(stands,
                    (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: true), out int2 stand, out string bwhy,
                    AIBrain.CanUseApproachPlan, AIBrain.ApproachRouteRejectWhy);
                if (AIBrain.CanUseApproachPlan(route) && route.walls.Count == 0)
                {
                    probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                    probe.CanActNow = false; probe.RouteSteps = route.path.Count; probe.WalkOnly = true;
                    probe.X = stand.x; probe.Y = stand.y;
                    probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"본 기지 경계 틈 ({stand.x},{stand.y})";
                    probe.TargetKey = $"place:boundary:{stand.x},{stand.y}";
                    return probe;
                }
                for (int gi = 0; gi < gaps.Count && gi < 3; gi++)
                {
                    var fg = gaps[gi];
                    if (AIBasePlanPlace.TryBasePlaceRootCut(server, player, g.item, fg, out _, out int rootSteps))
                    {
                        probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                        probe.CanActNow = false; probe.RouteSteps = Math.Max(1, rootSteps); probe.WalkOnly = true;
                        probe.X = fg.x; probe.Y = fg.y;
                        probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"본 기지 경계 틈 ({fg.x},{fg.y})";
                        probe.TargetKey = $"place:boundary:{fg.x},{fg.y}";
                        return probe;
                    }
                }
                int2 chosenGap = stands.Count > 0 ? stands[0] : farGaps[0];
                if (!string.IsNullOrEmpty(stickyTargetKey))
                {
                    foreach (var fg in farGaps)
                        if (string.Equals(stickyTargetKey, $"place:boundary:{fg.x},{fg.y}", StringComparison.Ordinal)) { chosenGap = fg; break; }
                    foreach (var st in stands)
                        if (string.Equals(stickyTargetKey, $"place:boundary:{st.x},{st.y}", StringComparison.Ordinal)) { chosenGap = st; break; }
                }
                probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = false;
                probe.CanActNow = false; probe.RouteSteps = -1; probe.WalkOnly = true;
                probe.X = chosenGap.x; probe.Y = chosenGap.y;
                probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"본 기지 경계 틈 ({chosenGap.x},{chosenGap.y})";
                probe.TargetKey = $"place:boundary:{chosenGap.x},{chosenGap.y}";
                probe.RouteWhy = route != null && route.walls.Count > 0
                    ? $"벽을 부숴야 갈 수 있음({route.walls.Count}개) — 기지 안은 벽 뚫기 0"
                    : AIBrain.ApproachRouteRejectWhy(route, bwhy);
                return probe;
            }
            for (int gi = 0; gi < gaps.Count && gi < 3; gi++)
            {
                var fg = gaps[gi];
                if (AIBasePlanPlace.TryBasePlaceRootCut(server, player, g.item, fg, out _, out int rootSteps))
                {
                    probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                    probe.CanActNow = false; probe.RouteSteps = Math.Max(1, rootSteps); probe.WalkOnly = true;
                    probe.X = fg.x; probe.Y = fg.y;
                    probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"본 기지 경계 틈 ({fg.x},{fg.y})";
                    probe.TargetKey = $"place:boundary:{fg.x},{fg.y}";
                    return probe;
                }
            }
            return probe;
        }

        if (t.Shape != null)
        {
            if (AITestSwitches.ChestSortActive && WouldChestSkipReadOnly(server, player, g, t))
                return probe;
            var left = Remaining(server, player, g.item, t.Shape, recordSkip: false);
            left.RemoveAll(p => IsSkipped(S, p));
            if (left.Count == 0) return probe;
            left.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
            int2 first = left[0];
            if (math.distance(me.xz, (float2)first) <= 6f)
            {
                probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                probe.CanActNow = true; probe.RouteSteps = 0;
                probe.X = first.x; probe.Y = first.y;
                probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({first.x},{first.y})";
                probe.TargetKey = $"place:{first.x},{first.y}";
                return probe;
            }
            var near = new PlaceTarget { Ref = t.Ref, Label = $"{t.Label}의 가장 가까운 칸 ({first.x},{first.y})", Center = first };
            var tr = new AITileReader(server);
            if (tr.Walkable(first)) near.Stands.Add(first); else SideStands(tr, me, first, near.Stands);
            int steps = ProbeGoRoute(server, player, near, 3, out string swhy);
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed && steps >= 0;
            probe.CanActNow = false; probe.RouteSteps = steps;
            probe.X = first.x; probe.Y = first.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({first.x},{first.y})";
            probe.TargetKey = $"place:{first.x},{first.y}";
            probe.RouteWhy = steps < 0 ? swhy : "";
            return probe;
        }

        bool planWalkBack = false;
        if (PlanPlace(t))
        {
            var pp = AIBasePlanPlace.ProbePlanSlot(server, player, g.item, t.Center, t.Ref.Kind == "plan" ? t.Ref.Item : null, t.ArriveR, stickyTargetKey);
            if (pp.Handled)
            {
                if (pp.ConfirmedImpossible || pp.Waiting) return probe;
                if (!pp.HasTarget && !pp.CanActNow && pp.RouteSteps < 0) return probe;
                probe.Eligible = true;
                probe.DirectNamed = directNamed;
                probe.HasAlternative = !directNamed && (pp.CanActNow || pp.RouteSteps >= 0);
                probe.CanActNow = pp.CanActNow;
                probe.RouteSteps = pp.RouteSteps;
                probe.WalkOnly = true;
                probe.X = pp.X;
                probe.Y = pp.Y;
                probe.Prefix = "놓기 자리 접근";
                probe.TargetLabel = $"기지 계획 자리 ({pp.X},{pp.Y})";
                probe.TargetKey = pp.TargetKey ?? $"plan:{pp.X},{pp.Y}";
                probe.RouteWhy = pp.RouteSteps < 0 ? (pp.RouteWhy ?? "") : "";
                return probe;
            }
            planWalkBack = pp.WalkBack;
        }

        if (t.ExactTile && !planWalkBack)
        {
            int far = math.max(math.abs(t.Center.x - meT.x), math.abs(t.Center.y - meT.y));
            if (far <= AIPlaceSpot.SearchR)
            {
                if (AIPlaceSpot.ForTile(server, player, g.item, t.Center, false, null, null, out _, out _, out bool noStand))
                {
                    probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
                    probe.CanActNow = true; probe.RouteSteps = 0;
                    probe.X = t.Center.x; probe.Y = t.Center.y;
                    probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
                    probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
                    return probe;
                }
                if (!noStand && AllFootprintVisible(me, t.Center, AIPlaceSpot.SizeOf(g.item)))
                    return probe;
            }
            else if (ExactTileVisibleRefusal(server, player, me, g.item, t.Center) != null)
            {
                return probe;
            }
            int steps = ProbeGoRoute(server, player, t, 3, out string ewhy);
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed && steps >= 0;
            probe.CanActNow = false; probe.RouteSteps = steps;
            probe.X = t.Center.x; probe.Y = t.Center.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
            probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
            probe.RouteWhy = steps < 0 ? ewhy : "";
            return probe;
        }

        bool inArea = !planWalkBack && InArea(server, player, t);
        bool area0 = !planWalkBack && t.Ref.Kind != "base" && t.Plots == null;
        string fullKey = $"{g.item}@{t.Center.x},{t.Center.y},{t.AreaR:F1}";
        if (!inArea && !(area0 && AIPlaces.PlaceFromHere(math.distance(me.xz, (float2)t.Center), t.AreaR, AIPlaceSpot.SearchR)))
        {
            int steps = ProbeAreaGoRoute(server, player, me, t, false, out _, out int filledNow, out string awhy);
            if (!planWalkBack && S.FullWhy != "" && S.FullKey == fullKey && AIPlaces.KeepFull(true, S.FullFilled, filledNow))
                return probe;
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed && steps >= 0;
            probe.CanActNow = false; probe.RouteSteps = steps;
            probe.X = t.Center.x; probe.Y = t.Center.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
            probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
            probe.RouteWhy = steps < 0 ? awhy : "";
            return probe;
        }

        int done = 0; foreach (var p in S.Placed) if (p.item == g.item && p.t >= S.Start && CountsIn(t, g.item, p.at)) done++;
        var area = t.AreaR > 0f ? new PlaceArea { center = t.Center, radius = t.AreaR, word = t.Label } : null;
        var opts = AIPlaceSpot.Candidates(server, player, g.item, $"{g.item} 놓기", "", true, out _, out _, false, area, areaOnly: true,
            hold: t.Ref.Kind == "tile" ? new PlaceHold { x = t.Center.x, y = t.Center.y, left = math.max(1, g.count) - done } : null, plan: false);
        if (opts.Count > 0)
        {
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed;
            probe.CanActNow = true; probe.RouteSteps = 0;
            probe.X = opts[0].tile.x; probe.Y = opts[0].tile.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
            probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
            return probe;
        }
        if (inArea)
        {
            if (area == null) return probe;
            bool beyond = AIPlaces.AreaBeyondLook(meT.x, meT.y, t.Center.x, t.Center.y, t.AreaR, AIPlaceSpot.SearchR);
            if (!beyond) return probe;
            int steps = ProbeAreaGoRoute(server, player, me, t, true, out int freeCount, out _, out string bwhy);
            if (freeCount <= 0) return probe;
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed && steps >= 0;
            probe.CanActNow = false; probe.RouteSteps = steps;
            probe.X = t.Center.x; probe.Y = t.Center.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
            probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
            probe.RouteWhy = steps < 0 ? bwhy : "";
            return probe;
        }
        {
            int steps = ProbeAreaGoRoute(server, player, me, t, false, out int freeCount, out _, out string gwhy);
            if (freeCount <= 0 && AIVision.CanSee(me, (float2)t.Center)) return probe;
            probe.Eligible = true; probe.DirectNamed = directNamed; probe.HasAlternative = !directNamed && steps >= 0;
            probe.CanActNow = false; probe.RouteSteps = steps;
            probe.X = t.Center.x; probe.Y = t.Center.y;
            probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = $"{t.Label} ({t.Center.x},{t.Center.y})";
            probe.TargetKey = $"place:{t.Center.x},{t.Center.y}";
            probe.RouteWhy = steps < 0 ? gwhy : "";
            return probe;
        }
    }

    // Summarizes the current place target label, coordinates, and last no-choice reason for approach-blocked reports.
    internal static string ApproachBlockFact(World server, Entity player, int x, int y)
    {
        int savedCursor = S.ShapeCursor;
        try
        {
            var t = Target(server, player, out _);
            string label = t != null && !string.IsNullOrEmpty(t.Label) ? t.Label : $"({x},{y})";
            string why = NoChoiceWhy;
            return string.IsNullOrEmpty(why) ? $"놓기 대상 {label} ({x},{y})" : $"놓기 대상 {label} ({x},{y}) — {why}";
        }
        finally { S.ShapeCursor = savedCursor; }
    }

    // 가방상자 실기결함 4: the goal's choices vanished with the reason told to nobody (LastWhy only reached a stall sentence that
    // a build with a menu open never made). Each build keeps why it had no goal choice; the goal observation (decision input
    // "작업 관측", report goal_observation) and the bag menu's line of the goal item carry it.
    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey)
    {
        var s = S; var g = AIBrain.Goal;
        s.LastWhyNoWay = false;
        var res = CandidatesNow(server, player, o, curKey);
        bool running = !string.IsNullOrEmpty(curKey) && (curKey.StartsWith("place", StringComparison.Ordinal) || curKey.StartsWith("dig", StringComparison.Ordinal) || MoveRunState.IsDestFarKey(curKey) || curKey.StartsWith("root:", StringComparison.Ordinal) || curKey.StartsWith("dropwait:", StringComparison.Ordinal));
        bool has = running || res.Exists(c => c.progress);
        bool isGoto = g.kind == GoalKind.Goto;
        if (isGoto && s.LastWhyNoWay && !has)
        {
            var target = Target(server, player, out _);
            if (target != null) AIBrain.NoteMoveRoute(target.Center, target.Stands, false);
        }
        if (has || PlacingDone || WaitingForBagTidy || (g.kind != GoalKind.Place && !isGoto && g.kind != GoalKind.Pickup))
            s.NoChoice = PlaceNoChoiceFact.Empty;
        else if (s.LastWhy == null || s.LastWhy.IsEmpty)
            s.NoChoice = new PlaceNoChoiceFact(isGoto, PlaceNoChoiceKind.NoCandidate, "진행할 후보 없음");
        else
            s.NoChoice = s.LastWhy.WithIsGoto(isGoto);
        s.NoChoiceNoWay = !has && !WaitingForBagTidy && (g.kind == GoalKind.Place || isGoto || g.kind == GoalKind.Pickup) && s.LastWhyNoWay;
        return res;
    }
    public static string NoChoiceText(GoalKind kind)
    {
        var nc = S.NoChoice;
        return nc == null || nc.IsEmpty ? "" : AIReportObs.RenderPlaceNoChoice(nc.WithIsGoto(kind == GoalKind.Goto));
    }
    // Reads the place/goto no-choice fact without creating per-character state.
    internal static PlaceNoChoiceFact PeekNoChoice(GoalKind kind)
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.PlaceGoal < cur.Slots.Length ? cur.Slots[AISlot.PlaceGoal] as State : null;
        var nc = s?.NoChoice;
        return nc == null || nc.IsEmpty ? PlaceNoChoiceFact.Empty : new PlaceNoChoiceFact(kind == GoalKind.Goto, nc.Kind, nc.Detail);
    }
    // Reads the place/goto no-choice text without creating per-character state.
    internal static string PeekNoChoiceText(GoalKind kind)
        => AIReportObs.RenderPlaceNoChoice(PeekNoChoice(kind));
    internal static string NoChoiceWhy => S.NoChoice == null || S.NoChoice.IsEmpty || S.NoChoice.Kind == PlaceNoChoiceKind.NoCandidate || S.NoChoice.Detail == "진행할 후보 없음" ? "" : S.NoChoice.Detail;
    internal static bool NoChoiceNoWay => NoChoiceWhy.Length > 0 && S.NoChoiceNoWay;
    private static List<AICandidate> CandidatesNow(World server, Entity player, AIObservation o, string curKey)
    {
        var res = new List<AICandidate>();
        var s = S;
        var g = AIBrain.Goal;
        if (g.kind == GoalKind.Pickup) { PickupCandidates(server, player, o, curKey, res); return res; }
        var t = Target(server, player, out string err);
        if (t == null) { s.LastWhy = string.IsNullOrEmpty(err) ? PlaceNoChoiceFact.Empty : new PlaceNoChoiceFact(g.kind == GoalKind.Goto, PlaceNoChoiceKind.TargetError, err); return res; }
        float3 me = o.pos;
        if (g.kind == GoalKind.Goto)
        {
            if (Arrived(server, player, t, out _)) { s.LastWhy = new PlaceNoChoiceFact(true, PlaceNoChoiceKind.AlreadyArrived, $"이미 {t.Label}에 있음"); return res; }
            bool ranged = InRange(t);
            PlaceNoChoiceFact why0 = s.LastWhy; s.LastWhy = null;
            var point = ranged ? new List<AICandidate>() : res; int before = point.Count;
            RouteKey = ranged ? "route-point" : "route";
            try { Go(server, player, curKey, t, "목표 — 그곳으로 가기", point); } finally { RouteKey = "route"; }
            bool noWay = point.Count == before && s.LastWhy != null;
            if (ranged && !noWay)
            {
                if (point.Count == 0) { s.LastWhy = why0; return res; }
                s.RangeRef = null; s.RangeWhy = ""; s.RangeStands.Clear();
                LogChanged("range", AIFarDest.RangeReleasedLine(t.Label));
                res.AddRange(point); s.LastWhy = why0; return res;
            }
            var range = new PlaceTarget { Ref = t.Ref, Label = t.Label, Center = t.Center, ArriveR = t.ArriveR, AreaR = AIFarDest.Radius };
            if (!ranged)
            {
                if (s.LastWhy == null) s.LastWhy = why0;
                if (!AIFarDest.RangeGoto(t.Ref.Kind == "tile", noWay)) return res;
                PlaceNoChoiceFact pointWhy = s.LastWhy; s.LastWhy = PlaceNoChoiceFact.Empty; var probe = new List<AICandidate>();
                AreaGo(server, player, curKey, range, "목표 — 그 둘레(범위)로 가기", probe, false, out _, out _, true);
                if (!AIFarDest.TakeRange(t.Ref.Kind == "tile", noWay, s.RangeStands.Count)) { s.RangeStands.Clear(); s.LastWhy = pointWhy; return res; }
                s.RangeRef = t.Ref; s.RangeWhy = pointWhy?.Detail ?? "";
                LogChanged("range", AIFarDest.RangeLine(t.Label, s.RangeWhy));
                res.AddRange(probe);
                s.LastWhy = probe.Count == 0 && s.LastWhy != null && !s.LastWhy.IsEmpty
                    ? new PlaceNoChoiceFact(true, PlaceNoChoiceKind.NoRoute, AIFarDest.NoWayWhy(s.RangeWhy, s.LastWhy.Detail))
                    : why0;
                return res;
            }
            s.RangeWhy = s.LastWhy?.Detail ?? "";
            s.LastWhy = PlaceNoChoiceFact.Empty; int before2 = res.Count;
            AreaGo(server, player, curKey, range, "목표 — 그 둘레(범위)로 가기", res, false, out _, out _, true);
            s.LastWhy = res.Count == before2 && s.LastWhy != null && !s.LastWhy.IsEmpty
                ? new PlaceNoChoiceFact(true, PlaceNoChoiceKind.NoRoute, AIFarDest.NoWayWhy(s.RangeWhy, s.LastWhy.Detail))
                : why0;
            return res;
        }
        if (g.kind != GoalKind.Place) return res;
        AIBody.InventoryCounts(server, player).TryGetValue(g.item, out int have);
        if (s.Contents != null && s.Contents.On)
        {
            bool going = ContentsGoing(server, player);
            if (going && s.Contents.WaitingTidy) return res;
            if (going && GoContents(server, player, curKey, res)) return res;
            EndContents(server, "no way to them");
            AIGoals.CheckSoon();
            if (have <= 0 || PlacedSinceStart(g.item) >= Math.Max(1, g.count)) return res;   // all placed: the goal ends at that check
        }
        if (have <= 0) { if (!GoDrop(server, player, curKey, g.item, t, res)) s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.MissingItem, $"가방에 {g.item} 없음"); return res; }
        if (BoundaryGoal(g, t))
        {
            var boundary = AIBasePlan.WallBoundary(server, player);
            if (boundary == null) return res;
            return BoundaryCandidates(server, player, curKey, g, boundary, res);
        }
        if (t.Shape != null)
        {
            var left = Remaining(server, player, g.item, t.Shape);
            left.RemoveAll(p => IsSkipped(s, p));   // 검수 F4
            if (left.Count == 0) { s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, s.Skipped.Count > 0 ? $"남은 칸은 모두 놓을 수 없음 — {AIPlaces.SkippedText(SkipList(s))}" : "모양의 남은 칸이 없음(모두 놓임)"); return res; }
            left.Sort((a, b) => math.distance(me.xz, (float2)a).CompareTo(math.distance(me.xz, (float2)b)));
            int2 first = left[0];
            if (math.distance(me.xz, (float2)first) > 6f)
            {
                var near = new PlaceTarget { Ref = t.Ref, Label = $"{t.Label}의 가장 가까운 칸 ({first.x},{first.y})", Center = first };
                var tr = new AITileReader(server);
                if (tr.Walkable(first)) near.Stands.Add(first); else SideStands(tr, me, first, near.Stands);
                Go(server, player, curKey, near, $"{g.item}을(를) {t.Label}에 놓으려고", res);
                return res;
            }
            var order = Chain(left, first);
            if (AITestSwitches.ChestSortActive)
            {
                // 상자분류정리 K3 검수 B3 (review-k34): a chest shape — asked here too (the batch may be built before the goal's first check);
                // skipped: no batch (GoalDone ends the goal with the words)
                if (ChestSkip(server, player, g, t) != null) return res;
            }
            string k = $"placetiles:{g.item}@{first.x},{first.y}";
            if (curKey.StartsWith("placetiles:")) return res;   // the running batch goes on ("continue")
            res.Add(new AICandidate { kind = "placetiles", key = k, itemId = g.item, tiles = order, progress = true });
            return res;
        }
        // 기지 설계 B9 (design 6.1 장소별 표): a base item for one of these places, the place inside the main base — the design's slot (in
        // reach: placed there; far: the walk to it) instead of the area's spots; no slot: no option, the step waits or stops (the hook's words)
        if (PlanPlace(t))
        {
            var po = AIBasePlanPlace.Options(server, player, g.item, $"{g.item} 놓기", $"까닭: 목표 — {g.item}을(를) {t.Label}에 놓기(기지 설계 계획 자리).", true, false, out string pnone, t.Center, t.Ref.Kind == "plan" ? t.Ref.Item : null, t.ArriveR);
            if (po != null)
            {
                if (po.Count == 0) { s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, pnone ?? $"{g.item} 계획 자리 없음"); AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail); }
                res.AddRange(po);
                return res;
            }
            if (AIBasePlanPlace.LastWalkBack)
            {
                int before = res.Count;
                s.LastWhy = PlaceNoChoiceFact.Empty;
                AreaGo(server, player, curKey, t, $"{g.item}을(를) 기지 설계 자리에 놓으려고", res);
                if (res.Count == before)
                {
                    string wb = AIPlaces.WalkBackWhy(s.LastWhy?.Detail ?? "", g.item.ToString(), t.Label, out bool wbBlocked);
                    s.LastWhy = string.IsNullOrEmpty(wb) ? PlaceNoChoiceFact.Empty : new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoRoute, wb);
                    if (wbBlocked) AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail);
                }
                return res;
            }
        }
        if (t.ExactTile)
        {
            int2 meT = AIEdge.StandTile(server, me);
            int far = math.max(math.abs(t.Center.x - meT.x), math.abs(t.Center.y - meT.y));
            if (far > AIPlaceSpot.SearchR)
            {
                string visRefusal = ExactTileVisibleRefusal(server, player, me, g.item, t.Center);
                if (visRefusal != null)
                {
                    s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, visRefusal);
                    AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail);
                    return res;
                }
                Go(server, player, curKey, t, $"{g.item}을(를) 지정한 칸 ({t.Center.x},{t.Center.y})에 놓으려고", res);
                return res;
            }
            int exactDone = 0; foreach (var p in s.Placed) if (p.item == g.item && p.t >= s.Start && CountsIn(t, g.item, p.at)) exactDone++;
            var exactOpt = AIPlaceSpot.ExactTileCandidate(server, player, g.item, t.Center, $"{g.item} 놓기",
                $"까닭: 목표 — {g.item}을(를) 지정한 칸 ({t.Center.x},{t.Center.y})에 놓기({exactDone}/{math.max(1, g.count)}).", true, out string exactNone, out bool noStand);
            if (exactOpt == null)
            {
                if (noStand)
                {
                    int before = res.Count;
                    s.LastWhy = PlaceNoChoiceFact.Empty;
                    Go(server, player, curKey, t, $"{g.item}을(를) 지정한 칸 ({t.Center.x},{t.Center.y})에 놓으려고", res);
                    if (res.Count > before || s.LastWhy == null || s.LastWhy.IsEmpty) return res;
                    exactNone = string.IsNullOrEmpty(exactNone) ? s.LastWhy.Detail : $"{exactNone}; {s.LastWhy.Detail}";
                }
                s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, exactNone ?? $"({t.Center.x},{t.Center.y})에 {g.item} 놓을 수 없음");
                AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail);
                return res;
            }
            s.FullWhy = "";
            res.Add(exactOpt);
            return res;
        }
        bool inArea = InArea(server, player, t);
        bool area0 = t.Ref.Kind != "base" && t.Plots == null;
        string fullKey = $"{g.item}@{t.Center.x},{t.Center.y},{t.AreaR:F1}";
        if (!inArea && !(area0 && AIPlaces.PlaceFromHere(math.distance(me.xz, (float2)t.Center), t.AreaR, AIPlaceSpot.SearchR)))
        {
            if (s.FullWhy != "" && s.FullKey == fullKey)
            {
                AreaGo(server, player, "", t, "", null, false, out int filledNow, out _);   // the count only
                if (AIPlaces.KeepFull(true, s.FullFilled, filledNow)) { s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, s.FullWhy); AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail); return res; }
                s.FullWhy = "";
            }
            AreaGo(server, player, curKey, t, $"{g.item}을(를) 놓으려고", res);
            return res;
        }
        int done = 0; foreach (var p in s.Placed) if (p.item == g.item && p.t >= s.Start && CountsIn(t, g.item, p.at)) done++;
        var area = t.AreaR > 0f ? new PlaceArea { center = t.Center, radius = t.AreaR, word = t.Label } : null;
        var opts = AIPlaceSpot.Candidates(server, player, g.item, $"{g.item} 놓기", $"까닭: 목표 — {g.item}을(를) {t.Label}에 놓기({done}/{math.max(1, g.count)}).", true, out string none, out int outside, false, area, areaOnly: true,
            hold: t.Ref.Kind == "tile" ? new PlaceHold { x = t.Center.x, y = t.Center.y, left = math.max(1, g.count) - done } : null, plan: false);
        if (opts.Count == 0)
        {
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, none ?? $"{t.Label}에서 {g.item} 놓을 자리가 없음");
            if (!inArea)
            {
                string here = s.LastWhy.Detail; int before = res.Count;
                AreaGo(server, player, curKey, t, $"{g.item}을(를) 놓으려고", res);
                if (res.Count == before) s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoRoute, here + "; " + (s.LastWhy?.Detail ?? ""));
            }
            else if (area != null)
            {
                int2 meT = AIEdge.StandTile(server, me);
                bool beyond = AIPlaces.AreaBeyondLook(meT.x, meT.y, t.Center.x, t.Center.y, t.AreaR, AIPlaceSpot.SearchR);
                if (!(beyond && AreaGo(server, player, curKey, t, $"{g.item}을(를) 놓으려고", res, true, out int filled, out string kinds)))
                {
                    AreaGo(server, player, "", t, "", null, false, out filled, out kinds);
                    s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, $"{g.item} 놓기: " + AIPlaces.InAreaNoSpotText(t.Label, t.AreaR, filled, kinds, outside));
                    if (AIPlaces.FullVerdictLasts(beyond && AIPlaces.AreaBeyondLookFree(meT.x, meT.y, t.Center.x, t.Center.y, t.AreaR, AIPlaceSpot.SearchR, (x, y) => s.Area.Holds((x, y), out _)))) { s.FullWhy = s.LastWhy.Detail; s.FullKey = fullKey; s.FullFilled = filled; } else s.FullWhy = "";
                }
                else s.LastWhy = PlaceNoChoiceFact.Empty;
            }
            if (s.LastWhy != null && !s.LastWhy.IsEmpty) AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail);
            return res;
        }
        s.FullWhy = "";   // spots exist: the area is not full
        res.AddRange(opts);
        return res;
    }

    private static List<AICandidate> BoundaryCandidates(World server, Entity player, string curKey, AIGoal g, AIBasePlan.BoundaryStatus boundary, List<AICandidate> res)
    {
        var s = S;
        if (boundary.Targets.Count > 0)
        {
            var options = AIPlaceSpot.Candidates(server, player, g.item, $"{g.item} 놓기", "본 기지의 열린 경계 틈 메우기", true,
                out _, out _, false, null, areaOnly: false, hold: null, plan: false, boundary: boundary.Targets);
            if (options.Count > 0) { s.LastWhy = PlaceNoChoiceFact.Empty; return options; }
            var me = AIBody.Pos(server, player);
            var tr = new AITileReader(server);
            var gaps = new List<int2>(boundary.Targets);
            gaps.Sort((a, b) => math.distancesq(me.xz, (float2)a).CompareTo(math.distancesq(me.xz, (float2)b)));
            var stands = new List<int2>();
            var anchor = AIEdge.StandTile(server, me);
            foreach (var tile in gaps)
            {
                if (math.cmax(math.abs(tile - anchor)) <= AIPlaceSpot.SearchR) continue;
                SideStands(tr, me, tile, stands);
                if (stands.Count >= 3) break;
            }
            if (stands.Exists(t => curKey == $"dig:{t.x},{t.y}")) return res;
            var route = AIApproachSearch.FirstOfThree<int2, TunnelPlan>(stands,
                (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: true), out int2 stand, out _,
                AIBrain.CanUseApproachPlan, AIBrain.ApproachRouteRejectWhy);
            if (route != null && route.walls.Count == 0)
            {
                var walk = AIApproach.WalkCandidate(stand, "본 기지 경계", true);
                walk.digWalkOnly = true;
                res.Add(walk);
                s.LastWhy = PlaceNoChoiceFact.Empty;
                return res;
            }
            for (int gi = 0; gi < gaps.Count && gi < 3; gi++)
            {
                var tile = gaps[gi];
                if (AIBasePlanPlace.TryBasePlaceRootCut(server, player, g.item, tile, out int2 rootTile, out _))
                {
                    string rk = $"root:{rootTile.x},{rootTile.y}";
                    if (curKey == rk) return res;
                    res.Add(new AICandidate { kind = "root", key = rk, tile = rootTile, itemId = g.item, targetLabel = "본 기지 경계", progress = true });
                    s.LastWhy = PlaceNoChoiceFact.Empty;
                    return res;
                }
            }
        }
        string desc = boundary.Describe();
        s.LastWhy = string.IsNullOrEmpty(desc) ? PlaceNoChoiceFact.Empty : new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoSpot, desc);
        if (!s.LastWhy.IsEmpty) AIPlaceSpot.NoteBlocked(player, s.LastWhy.Detail);
        return res;
    }

    // 가방상자 실기결함 3: the walk into a tile goal's area. The stands are the area's free walkable tiles (no object on them,
    // one free side to come from), nearest first — before, only the centre and its four sides, which the AI's own chests filled
    // (the walk's planner then gave an unrelated reason). None: the fact of the area (how many tiles objects fill).
    private static void AreaGo(World server, Entity player, string curKey, PlaceTarget t, string purpose, List<AICandidate> res)
        => AreaGo(server, player, curKey, t, purpose, res, false, out _, out _);
    // 검수 2 N1: towardCentre — standing in the area at its edge: only stands nearer the centre than the AI by more than a tile,
    // nearest the centre first (no stand: nothing is added and LastWhy is left to the caller). filled / kinds: the area's tiles
    // objects fill, for the caller's reason.
    // fardest 1: knownOnly — the area's tiles as this AI knows them (AITravel.KnownWalkable, a remembered big object as filled): a far goto's range
    // reads no ground it has not seen (the place goals near their area: the game's tiles, as before)
    private static bool AreaGo(World server, Entity player, string curKey, PlaceTarget t, string purpose, List<AICandidate> res, bool towardCentre, out int filled, out string kindsText, bool knownOnly = false)
    {
        filled = 0; kindsText = "";
        // res null: the count of the area only (any area kind; no walk)
        if ((t.Ref.Kind != "tile" || t.AreaR <= 0f) && !(res == null && t.AreaR > 0f)) { if (towardCentre || res == null) return false; int before0 = res.Count; Go(server, player, curKey, t, purpose, res); return res.Count > before0; }
        float3 me = AIBody.Pos(server, player);
        var tr = new AITileReader(server);
        HashSet<int2> occ;
        try { occ = new HashSet<int2>(AIObjects.OccupiedInView(server, player)); occ.UnionWith(AIObjects.BlockedInView(server, player, out _)); } catch { occ = new HashSet<int2>(); }
        BigObjectMemory big = null;
        if (knownOnly) try { big = AIObjects.BigSeen(player); } catch { }
        bool Ground(int2 p) => knownOnly ? AITravel.KnownWalkable(p) && (big == null || !big.Has(p.x, p.y)) : tr.Walkable(p) && !AIFarm.IsWater(tr, p);
        bool Free(int2 p) => Ground(p) && !occ.Contains(p);
        var kinds = new Dictionary<string, int>();
        int r = (int)math.ceil(t.AreaR);
        // 가방상자 실기4 결함 3: a tile of the area out of view is what it was last seen as (S.Area), or a remembered chest /
        // station (AIBase, AIMemory) — before, only what is in view counted, so away from the area its objects read as free tiles
        var seen = S.Area; seen.For((t.Center.x, t.Center.y), t.AreaR);
        Dictionary<int2, string> known = null;
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                var p = t.Center + new int2(dx, dy);
                if (math.length(new float2(dx, dy)) > t.AreaR) continue;
                bool inView = AIVision.CanSee(me, (float2)p), occupied = occ.Contains(p);
                string k = !occupied ? null : AIObjects.ObjectAt(player, p, out ObjectID oid) && oid != ObjectID.None ? oid.ToString() : "물건";
                seen.Note((p.x, p.y), inView, AIPlaces.LastingObject(occupied, AIObjects.CritterOnly(player, p)), k);
                if (!occupied && !inView)
                {
                    if (known == null) known = RememberedObjects();
                    if (seen.Holds((p.x, p.y), out k) || known.TryGetValue(p, out k)) { occupied = true; occ.Add(p); if (string.IsNullOrEmpty(k)) k = "물건"; }
                }
                if (occupied)
                {
                    filled++;
                    kinds.TryGetValue(k, out int n); kinds[k] = n + 1;
                }
            }
        var kl = new List<string>(); foreach (var kv in kinds) kl.Add($"{kv.Key} {kv.Value}");
        kindsText = string.Join(", ", kl);
        if (res == null) return false;
        // 가방상자 실기2 [2]: the stands are the area's free tiles reached on foot from the AI's tile (objects block, as chests do);
        // none reached (검수 1 지적 1): the free tiles with a free side as before, for the planner (it digs through walls)
        int2 meT = AIEdge.StandTile(server, me);
        var reached = AIPlaces.AreaGoStands((meT.x, meT.y), me.x, me.z, (t.Center.x, t.Center.y), t.AreaR, (x, y) => Free(new int2(x, y)),
            (x, y) => knownOnly ? AITravel.KnownWalkable(new int2(x, y)) : tr.Walkable(new int2(x, y)) && !AIFarm.IsWater(tr, new int2(x, y)), out int freeTiles, out int unreached, out bool fallback, out bool objectsOnly);
        var stands = reached.ConvertAll(p => new int2(p.x, p.y));
        if (knownOnly) { S.RangeStands.Clear(); S.RangeStands.AddRange(reached); }   // fardest 검수 중요 1: the goto range's stands for its arrive rule
        if (towardCentre)
        {
            float mine = math.distance(me.xz, (float2)t.Center);
            stands.RemoveAll(p => math.distance((float2)p, (float2)t.Center) >= mine - 1f);
            if (stands.Count == 0) return false;
            stands.Sort((a, b) => math.distance((float2)a, (float2)t.Center).CompareTo(math.distance((float2)b, (float2)t.Center)));
        }
        else if (stands.Count == 0)
        {
            string standWhy = freeTiles > 0 && objectsOnly ? AIPlaces.UnreachedStandText(t.Label, t.AreaR, unreached, filled, kindsText) : AIPlaces.NoStandText(t.Label, t.AreaR, filled, kindsText);
            S.LastWhy = new PlaceNoChoiceFact(AIBrain.Goal.kind == GoalKind.Goto, PlaceNoChoiceKind.NoStand, standWhy);
            if (!knownOnly) LogChanged(RouteKey, "PLACEGOAL: no stand in " + t.Label + ": " + standWhy);
            return false;
        }
        // (AreaGoStands gives them nearest to the AI first)
        var into = new PlaceTarget { Ref = t.Ref, Label = t.Label, Center = t.Center, ArriveR = t.ArriveR, AreaR = t.AreaR };
        into.Stands.AddRange(stands);
        int before = res.Count;
        // a walk that still finds no route says the area's fact (the route reason stays in the log line): reached stands — that
        // none of the tried ones has a known way; the old stands — that objects close the area in, only when objects alone part
        // it from the AI (else the planner's reason, as before)
        int tries = fallback ? AIPlaces.OldWalkTries : AIPlaces.AreaWalkTries;
        string areaFact = !fallback ? AIPlaces.NoAreaWalkText(t.Label, t.AreaR, stands.Count, math.min(tries, stands.Count))
            : objectsOnly ? AIPlaces.UnreachedStandText(t.Label, t.AreaR, unreached, filled, kindsText) : null;
        // 가방상자 실기4 결함 3 (placefull: PREP unsliced=6 on every build, HITCH 84): the same stands asked again from about the
        // same tile within NoWalkKeepSeconds of a walk that found no way are not planned again — the reason stays
        var ask = new System.Text.StringBuilder(towardCentre ? "c" : "a");
        for (int i = 0; i < stands.Count && i < tries; i++) ask.Append('|').Append(stands[i].x).Append(',').Append(stands[i].y);
        var st = S; float nowT = Time.realtimeSinceStartup;
        return TryAreaGoCached(st, ask, nowT, meT, () => Go(server, player, curKey, into, purpose, res, tries, areaFact), () => res.Count > before);
    }

    private static bool TryAreaGoCached(State st, System.Text.StringBuilder ask, float nowT, int2 meT, Action runGo, Func<bool> hasNewChoice)
    {
        if (AIPlaces.ReuseNoWalk(st.NoWalkAsk == ask.ToString(), nowT - st.NoWalkAt, math.cmax(math.abs(meT - st.NoWalkFrom)))) { st.LastWhy = st.NoWalkWhy; st.LastWhyNoWay = st.NoWalkNoWay; return false; }
        PlaceNoChoiceFact prevWhy = st.LastWhy; st.LastWhy = null; bool prevNoWay = st.LastWhyNoWay; st.LastWhyNoWay = false;
        runGo();
        if (st.LastWhy != null) { st.NoWalkAsk = ask.ToString(); st.NoWalkAt = nowT; st.NoWalkFrom = meT; st.NoWalkWhy = st.LastWhy; st.NoWalkNoWay = st.LastWhyNoWay; }
        else { st.LastWhy = prevWhy; st.LastWhyNoWay = prevNoWay; st.NoWalkAsk = ""; st.NoWalkNoWay = false; }
        return hasNewChoice();
    }
    // crossfill2 C4 (실기 P1:10944·11082, 4-2): a tile goal on a chest / station (remembered, or an object in view) is reached from its side — before,
    // the tile itself was the stand (its ground reads walkable), the walk ended "길 없음" a tile short and the LLM read a wall round it
    // 검수 S5: the remembered objects and the occupied tiles read once a frame
    private static int _ootFrame = -1; private static Entity _ootPlayer; private static Dictionary<int2, string> _ootKnown; private static HashSet<int2> _ootView;   // (per member: the frame and the player)
    private static bool ObjectOnTile(World server, Entity player, int2 t)
    {
        int f = Time.frameCount;
        if (f != _ootFrame || _ootPlayer != player) { _ootFrame = f; _ootPlayer = player; _ootKnown = null; _ootView = null; }
        try { if ((_ootKnown ?? (_ootKnown = RememberedObjects())).ContainsKey(t)) return true; } catch { }
        try { if (AIVision.CanSee(AIBody.Pos(server, player), (float2)t) && (_ootView ?? (_ootView = AIObjects.OccupiedInView(server, player))).Contains(t)) return true; } catch { }
        return false;
    }
    // remembered chests and stations by tile (their kind): objects that stand on a tile while out of view
    private static Dictionary<int2, string> RememberedObjects()
    {
        var res = new Dictionary<int2, string>();
        try { foreach (var c in AIBase.OwnChests()) res[c.tile] = c.id.ToString(); } catch { }
        try { foreach (var m in AIMemory.AllStations()) if (!AIShare.IsBaseGone(AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y), m.seenUnix)) res[m.tile] = m.id.ToString(); } catch { }
        return res;
    }

    // tiles in a walk order: from `first`, the nearest left each time
    private static List<int2> Chain(List<int2> left, int2 first)
    {
        var rest = new List<int2>(left); var res = new List<int2>();
        int2 at = first;
        while (rest.Count > 0 && res.Count < AIPlaces.MaxShapeTiles)
        {
            int bi = 0; float bd = float.MaxValue;
            for (int i = 0; i < rest.Count; i++) { float d = math.distance((float2)at, (float2)rest[i]); if (d < bd) { bd = d; bi = i; } }
            at = rest[bi]; res.Add(at); rest.RemoveAt(bi);
        }
        return res;
    }

    // the walk to a place: the dig option ("go to X", AIBrain.PlanC -> TunnelSkill) to one of its stands (3 tried)
    // 실기 D9 (AIGrave): the goto walk to one tile for another step (its stand tiles, the same walk and detour options).
    // Returns why there is none ("" when an option was added or that walk runs now). The place goal's own notes stay.
    public static string WalkTo(World server, Entity player, string curKey, int2 tile, string label, string purpose, List<AICandidate> res)
    {
        var t = new PlaceTarget { Ref = new PlaceRef { Kind = "tile", X = tile.x, Y = tile.y }, Label = label, Center = tile, ArriveR = 1.5f, AreaR = 3f };
        var tr = new AITileReader(server);
        if (tr.Walkable(tile) && !ObjectOnTile(server, player, tile)) t.Stands.Add(tile); else SideStands(tr, AIBody.Pos(server, player), tile, t.Stands);   // crossfill2 C4
        var s = S;
        PlaceNoChoiceFact lastWhy = s.LastWhy; string routeFact = s.RouteFact;
        bool lastWhyNoWay = s.LastWhyNoWay;
        s.LastWhy = PlaceNoChoiceFact.Empty; s.LastWhyNoWay = false;
        int before = res.Count;
        bool prevDirect = s.WalkToDirect;
        s.WalkToDirect = true;
        try { Go(server, player, curKey, t, purpose, res); }
        finally { s.WalkToDirect = prevDirect; }
        string why = res.Count > before ? "" : (s.LastWhy?.Detail ?? "");
        if (AIBrain.Goal.kind == GoalKind.Follow || AIBrain.Goal.kind == GoalKind.Hunt || AIBrain.Goal.kind == GoalKind.Grave)
            AIBrain.NoteMoveRoute(tile, t.Stands, res.Count > before);
        s.LastWhy = lastWhy; s.LastWhyNoWay = lastWhyNoWay; s.RouteFact = routeFact;
        return why;
    }

    // maxTries: the stands tried in order (3; the area walk-in tries up to AreaWalkTries (6) reached ones); failFact: the reason kept
    // when none has a route (null: the planner's reason)
    private static void Go(World server, Entity player, string curKey, PlaceTarget t, string purpose, List<AICandidate> res, int maxTries = 3, string failFact = null)
    {
        var s = S;
        bool isGoto = AIBrain.Goal.kind == GoalKind.Goto;
        bool directMove = isGoto || s.WalkToDirect;
        if (t.Stands.Count == 0)
        {
            if (!AIPlaces.DigInOffered(0, isGoto, t.ArriveR)) { s.LastWhy = new PlaceNoChoiceFact(isGoto, PlaceNoChoiceKind.NoStand, $"{t.Label} 둘레에 아는 걸을 수 있는 칸 없음"); s.LastWhyNoWay = true; return; }
            string dk = $"dig:{t.Center.x},{t.Center.y}";
            if (dk == curKey) return;
            TunnelPlan dplan = null; string dwhy = "";
            try { dplan = AIBrain.PlanC(server, player, t.Center, out dwhy); } catch (Exception e) { AIPlayerSpikeMod.LogError("place: dig-in plan failed", e); dwhy = e.GetType().Name; }
            if (!(directMove ? AIBrain.CanUseDirectMovePlan(dplan) : AIBrain.CanUseApproachPlan(dplan)))
            {
                string rejectWhy = AIBrain.ApproachRouteRejectWhy(dplan, dwhy);
                s.LastWhy = new PlaceNoChoiceFact(isGoto, PlaceNoChoiceKind.NoStand, AIPlaces.NoStandNoWayText(t.Label, rejectWhy));
                s.LastWhyNoWay = true;
                LogChanged(RouteKey, $"PLACEGOAL: no stand around {t.Label} and no dig route: {rejectWhy}");
                return;
            }
            var dedge = DigEdge(dplan);
            string dedgeText = EdgeText(dplan, dedge);
            s.RouteFact = dedgeText.Trim();
            res.Add(new AICandidate
            {
                kind = "dig", key = dk, tile = t.Center, digWall = false, targetLabel = t.Label, progress = true, digEdgeOk = dedge.ConvertAll(e => new int2(e.t.x, e.t.y)),
            });
            LogChanged(RouteKey, $"PLACEGOAL: no stand around {t.Label}; dig-in offered (path {dplan.path.Count}, walls {dplan.walls.Count})");
            return;
        }
        string why = "";
        for (int i = 0; i < t.Stands.Count && i < maxTries; i++)
        {
            int2 st = t.Stands[i];
            string k = $"dig:{st.x},{st.y}";
            if (k == curKey) return;
            var plan = AIBrain.PlanC(server, player, st, out why);
            if (!(directMove ? AIBrain.CanUseDirectMovePlan(plan) : AIBrain.CanUseApproachPlan(plan))) { why = AIBrain.ApproachRouteRejectWhy(plan, why); continue; }
            var edge = DigEdge(plan);
            string edgeText = EdgeText(plan, edge);
            s.RouteFact = edgeText.Trim();
            var walkEdgeOk = edge.ConvertAll(e => new int2(e.t.x, e.t.y));
            var walk = AIApproach.WalkCandidate(st, t.Label, true);
            walk.digEdgeOk = walkEdgeOk;
            res.Add(walk);
            return;
        }
        s.LastWhy = new PlaceNoChoiceFact(isGoto, PlaceNoChoiceKind.NoRoute, failFact ?? $"{t.Label}(으)로 갈 길 없음({why})");
        s.LastWhyNoWay = true;
        LogChanged(RouteKey, $"PLACEGOAL: no route to {t.Label}: {why}{(failFact != null ? " — said as: " + failFact : "")}");
    }

    // ------------------------------------------------------------------ a base facility on the ground round the tile it stood on

    // the drops the place may pick up: round the lines of its item in the base it places in, none for a rect / line
    private static List<(FacilityDrop drop, FacilityGone line)> DropsOf(World server, ObjectID item, PlaceTarget t) =>
        AIFacilityBook.DropsFor(server, item, t == null || t.Shape != null ? null : AIBaseStockReader.BaseOf(t.Center.x, t.Center.y));
    private static int DropCount(World server, ObjectID item, PlaceTarget t) { int n = 0; foreach (var d in DropsOf(server, item, t)) n += d.drop.Count; return n; }

    private const int DropWaitSeconds = 1;
    // The walk to the first of them with a way (AIFacilityLines.DropRank, then the nearest; each read again here: before the walk and once
    // there), or the wait while the game pulls it into the bag. False: none lies there. True with nothing added: that walk or wait runs now, or LastWhy says why not.
    private static bool GoDrop(World server, Entity player, string curKey, ObjectID item, PlaceTarget t, List<AICandidate> res)
    {
        var s = S; var drops = DropsToPick(server, player, item, t);
        if (drops.Count == 0) return false;
        if (!AIBody.BagHasRoomFor(server, player, item)) { s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.MissingItem, AIFacilityLines.NoRoom(drops[0].line)); return true; }
        int went = GoPickUp(server, player, curKey, drops.ConvertAll(d => (d.tile, d.at, item)), res);
        if (went >= 0) s.Went = (drops[went].drop, drops[went].line);
        return true;
    }
    // the drops the place may pick up that lie there still, in the order it goes for them
    private static List<(int2 tile, float2 at, FacilityDrop drop, FacilityGone line)> DropsToPick(World server, Entity player, ObjectID item, PlaceTarget t)
    {
        float3 me = AIBody.Pos(server, player);
        var drops = new List<(int2 tile, float2 at, FacilityDrop drop, FacilityGone line)>();
        foreach (var d in DropsOf(server, item, t)) if (AIFacilityBook.Alive(server, d.drop, out float3 at)) drops.Add((AIBody.TileOf(at), at.xz, d.drop, d.line));
        int Rank(FacilityGone line) => AIFacilityLines.DropRank(line, AIAgent.Cur?.Name ?? "", t.Center.x, t.Center.y);
        drops.Sort((a, b) => { int d = Rank(a.line).CompareTo(Rank(b.line)); return d != 0 ? d : math.distance(me.xz, a.at).CompareTo(math.distance(me.xz, b.at)); });
        return drops;
    }
    // The destination approach to a drop GoDrop goes for: handed back once one of them is within reach or has a way, else the approach goes to
    // the one it was going to, or the first. Not one: none lies there, or the bag has no room. Nothing is written.
    private static DestApproachProbe ProbeDrop(World server, Entity player, AIGoal g, string stickyTargetKey, PlaceTarget t, DestApproachProbe probe)
    {
        var drops = DropsToPick(server, player, g.item, t);
        if (drops.Count == 0 || !AIBody.BagHasRoomFor(server, player, g.item)) return probe;
        string Key(int2 at) => $"place:drop:{at.x},{at.y}";
        int pick = 0, steps = -1; string why = "";
        bool here = InPickupReach(server, player, drops[0].at);
        if (!here)
        {
            var tr = new AITileReader(server);
            for (int i = 0; i < drops.Count && i < DropTries; i++)
            {
                int n = ProbeGoRoute(server, player, DropTarget(server, player, tr, drops[i].tile, drops[i].at, g.item), 3, out string w);
                if (n >= 0) { pick = i; steps = n; why = ""; break; }
                if (i == 0 || string.Equals(stickyTargetKey, Key(drops[i].tile), StringComparison.Ordinal)) { pick = i; why = w; }
            }
        }
        var tile = drops[pick].tile;
        probe.Eligible = true; probe.DirectNamed = IsDirectNamedPlace(g, t); probe.HasAlternative = !probe.DirectNamed && AIFacilityBook.InBaseChest(g.item, t.Center);
        probe.CanActNow = here; probe.RouteSteps = here ? 0 : steps;
        probe.WalkOnly = false;
        probe.X = tile.x; probe.Y = tile.y;
        probe.Prefix = "놓기 자리 접근"; probe.TargetLabel = DropLabel(g.item, tile);
        probe.TargetKey = Key(tile);
        probe.RouteWhy = why;
        return probe;
    }
    private const int DropTries = 3;   // how many of the drops, in their order, a way is looked for to
    private static string DropLabel(ObjectID item, int2 tile) => $"바닥의 {item} ({tile.x},{tile.y})";
    // where to walk to for a drop: the tiles the pickup reaches it from
    private static PlaceTarget DropTarget(World server, Entity player, AITileReader tr, int2 tile, float2 at, ObjectID item)
    {
        float reach = PickupReach(server, player);
        var to = new PlaceTarget { Ref = new PlaceRef { Kind = "tile", X = tile.x, Y = tile.y }, Label = DropLabel(item, tile), Center = tile, ArriveR = reach, AreaR = 3f };
        foreach (var p in AIPlaces.DropStands(tile.x, tile.y, at.x, at.y, reach)) { var q = new int2(p.x, p.y); if (tr.Walkable(q) && !AIFarm.IsWater(tr, q) && !ObjectOnTile(server, player, q)) to.Stands.Add(q); }
        return to;
    }
    private static bool InPickupReach(World server, Entity player, float2 at) => math.distance(AIBody.Pos(server, player).xz, at) <= PickupReach(server, player);
    private static float PickupReach(World server, Entity player)
    {
        var em = server.EntityManager;
        return em.HasComponent<AutoPickUpItemCD>(player) ? em.GetComponentData<AutoPickUpItemCD>(player).pickupDistance : 1.4f;
    }
    // The walk to the first of the drops with a way (up to maxTries, skipping duplicate tiles when scanning beyond DropTries),
    // or the wait while the game pulls the first into the bag. Returns index or -1 when none has a way.
    private static int GoPickUp(World server, Entity player, string curKey, List<(int2 tile, float2 at, ObjectID item)> drops, List<AICandidate> res, int maxTries = DropTries)
    {
        var s = S;
        s.LastWhy = PlaceNoChoiceFact.Empty;
        if (InPickupReach(server, player, drops[0].at))
        {
            string wait = $"dropwait:{drops[0].tile.x},{drops[0].tile.y}";
            if (curKey != wait) res.Add(new AICandidate { kind = "dropwait", key = wait, tile = drops[0].tile, itemId = drops[0].item, waitSeconds = DropWaitSeconds, progress = true });
            return 0;
        }
        var tr = new AITileReader(server);
        var triedTiles = maxTries > DropTries ? new HashSet<int2>() : null;
        for (int i = 0; i < drops.Count && i < maxTries; i++)
        {
            var (tile, at, item) = drops[i];
            if (triedTiles != null && !triedTiles.Add(tile)) continue;
            var to = DropTarget(server, player, tr, tile, at, item);
            int before = res.Count;
            Go(server, player, curKey, to, $"{item}을(를) 바닥에서 주우려고", res);
            if (res.Count > before) { var walk = res[res.Count - 1]; walk.digArrive = AIPlaces.DropArrive(math.distance((float2)walk.tile, at), PickupReach(server, player)); return i; }
            if (to.Stands.Exists(p => curKey == $"dig:{p.x},{p.y}")) return i;
        }
        return -1;
    }
    /// <summary>The line whose drop this goal went for and that lies there no more: the one it has in its bag (0: none).</summary>
    internal static int Picked(World server, ObjectID item)
    {
        var g = AIBrain.Goal; var went = S.Went;
        return went.line != null && g != null && g.kind == GoalKind.Place && g.item == item && !AIFacilityBook.Alive(server, went.drop, out _) ? went.line.N : 0;
    }

    internal static bool TryReadRecoveryPlace(World server, Entity player, out bool isShape, out bool placingDone, out int placedSinceStart, out string baseId, out PlaceTarget target, out (FacilityDrop drop, FacilityGone line) went)
    {
        isShape = false; placingDone = false; placedSinceStart = 0; baseId = null; target = null; went = default;
        var g = AIBrain.Goal;
        if (g == null || g.kind != GoalKind.Place) return false;
        var s = AIAgent.Cur?.Peek<State>(AISlot.PlaceGoal);
        placingDone = s != null && PlacingDone;
        placedSinceStart = s != null ? PlacedSinceStart(g.item) : 0;
        went = s != null ? s.Went : default;
        target = Target(server, player, out _);
        isShape = target != null ? target.Shape != null : AIPlaces.IsShapeWhere(g.where);
        baseId = (target == null || target.Shape != null) ? null : AIBaseStockReader.BaseOf(target.Center.x, target.Center.y);
        return true;
    }

    internal static List<(int2 tile, float2 at, FacilityDrop drop, FacilityGone line)> PeekDropsToPick(World server, Entity player, ObjectID item, PlaceTarget t) =>
        DropsToPick(server, player, item, t);

    internal static void NotePickedDrop(FacilityDrop drop, FacilityGone line)
    {
        var s = AIAgent.Cur?.Peek<State>(AISlot.PlaceGoal);
        if (s != null && drop != null && line != null) s.Went = (drop, line);
    }

    // ------------------------------------------------------------------ the contents of a chest put back

    /// <summary>This goal put the chest of item back (its event); drops: its contents on the ground.</summary>
    internal static void NoteChestBack(ObjectID item, FacilityEvent chest, List<FacilityDrop> drops)
    {
        var g = AIBrain.Goal; var s = S;
        if (g != null && g.IsReal && g.kind == GoalKind.Place && g.item == item) (s.Contents ?? (s.Contents = new FacilityPile())).Add(chest, drops);
    }
    private static string ChestBackTail() => S.ChestBack;
    // the contents a step of the same plan left for this place goal; another plan's goal: they stay where they lie
    private static void TakeLater(AIGoal g)
    {
        var s = S;
        if (s.Later.pile == null || s.Later.plan == g.source && g.kind != GoalKind.Place) return;
        if (s.Later.plan == g.source) s.Contents = s.Later.pile;
        s.Later = default;
    }
    /// <summary>The goal's placing is done; its chest's contents are being picked up or that is over.</summary>
    internal static bool PlacingDone => S.Contents != null && (S.Contents.On || S.Contents.Over);
    /// <summary>Whether place-contents pickup or pickup goal is paused waiting for one automatic bag tidy pass.</summary>
    internal static bool WaitingForBagTidy
    {
        get
        {
            var s = AIAgent.Cur?.Peek<State>(AISlot.PlaceGoal);
            if (s == null) return false;
            if (s.Contents != null && s.Contents.On && s.Contents.WaitingTidy) return true;
            if (s.Pickup != null && s.Pickup.Pile.WaitingTidy) return true;
            return false;
        }
    }
    internal static int PickupPickedCount()
    {
        var s = AIAgent.Cur?.Peek<State>(AISlot.PlaceGoal);
        return s?.Pickup?.Picked ?? 0;
    }
    internal static void FinishPickupShort(string why)
    {
        var s = S;
        var p = s.Pickup;
        if (p == null || p.Picked <= 0) return;
        p.Pile.End();
        p.NoWayDone = true;
        if (!string.IsNullOrEmpty(why))
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoRoute, why);
    }
    /// <summary>Returns chest tiles whose post-place contents pickup belongs to planSource.</summary>
    internal static List<(int x, int y)> ActiveContentsTiles(string planSource)
    {
        var tiles = new List<(int x, int y)>();
        if (string.IsNullOrEmpty(planSource)) return tiles;
        var s = AIAgent.Cur?.Peek<State>(AISlot.PlaceGoal);
        if (s == null) return tiles;
        var g = AIGoals.PeekGoal(AIAgent.Cur);
        if (g != null && g.IsReal && g.kind == GoalKind.Place && g.source == planSource && s.Contents != null && !s.Contents.Over)
            foreach (var ch in s.Contents.Chests) if (!tiles.Contains((ch.X, ch.Y))) tiles.Add((ch.X, ch.Y));
        if (s.Later.pile != null && s.Later.plan == planSource && !s.Later.pile.Over)
            foreach (var ch in s.Later.pile.Chests) if (!tiles.Contains((ch.X, ch.Y))) tiles.Add((ch.X, ch.Y));
        return tiles;
    }
    // the contents that lie there and the bag (including pouches) can carry, the nearest first
    private static List<(int2 tile, float2 at, ObjectID item)> ContentsLeft(World server, Entity player)
    {
        var l = new List<(int2 tile, float2 at, ObjectID item)>(); float3 me = AIBody.Pos(server, player);
        foreach (var d in S.Contents.Drops)
        {
            ObjectID id = AIFacilityBook.IdOf(d.Item);
            if (AIFacilityBook.CanCarryDrop(server, player, d, out float3 at)) l.Add((AIBody.TileOf(at), at.xz, id));
        }
        l.Sort((a, b) => math.distance(me.xz, a.at).CompareTo(math.distance(me.xz, b.at)));
        return l;
    }
    // asked once the goal's placing is done: its chest's contents are still being picked up (FacilityPile)
    private static bool ContentsGoing(World server, Entity player)
    {
        var c = S.Contents;
        if (c == null || c.Over) return false;
        if (!c.On && AIPlanner.NextPutsBack(AIBrain.Goal)) { S.Later = (AIBrain.Goal.source, c); S.Contents = null; return false; }
        int aliveCount = 0;
        foreach (var d in c.Drops) if (AIFacilityBook.Alive(server, d, out _)) aliveCount++;
        if (aliveCount < c.Drops.Count)
        {
            c.Drops.Clear();
            c.Drops.AddRange(AIFacilityBook.LiveContentsDrops(server, c.Chests));
            aliveCount = 0;
            foreach (var d in c.Drops) if (AIFacilityBook.Alive(server, d, out _)) aliveCount++;
        }
        if (aliveCount == 0)
        {
            FinishContents(server, "none left to pick up");
            return false;
        }
        var left = ContentsLeft(server, player);
        float now = Time.realtimeSinceStartup;
        if (left.Count == 0)
        {
            bool tidyRunning = AIBrain.AutoBagTidyRunningNow();
            bool tidyPending = !c.TidyWaited && AIBrain.AutoBagTidyPending(server, player);
            if ((tidyRunning || tidyPending) && c.WaitTidy(now, tidyRunning)) return true;
            if (c.WaitingTidy) c.ResumeAfterTidy(now);
            FinishContents(server, "bag full");
            return false;
        }
        if (c.WaitingTidy) c.ResumeAfterTidy(now);
        string over = c.Look(now, left.Count, InPickupReach(server, player, left[0].at));
        if (over == null) return true;
        FinishContents(server, over);
        return false;
    }
    // the walk or the wait to the next of them (false: none has a way)
    private static bool GoContents(World server, Entity player, string curKey, List<AICandidate> res)
    {
        var left = ContentsLeft(server, player);
        return left.Count > 0 && GoPickUp(server, player, curKey, left, res) >= 0;
    }
    private static void FinishContents(World server, string why)
    {
        var s = S; var c = s.Contents;
        if (c == null || c.Over) return;
        c.End();
        AIFacilityBook.SyncSpillsAfterContents(server, c.Chests);
        s.ChestBack = AIFacilityBook.ChestBack(server, c.Chests);
        AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: pickup of the chest's contents over ({why}){s.ChestBack}");
    }
    /// <summary>Their picking up, when it is on, is over whatever is left; what is said of them is as of now.</summary>
    internal static void EndContents(World server, string why)
    {
        var c = S.Contents;
        if (c == null || !c.On) return;
        FinishContents(server, why);
    }

    // ------------------------------------------------------------------ GoalKind.Pickup (remaining chest contents on ground)

    private static PlaceTarget PickupTileTarget(World server, Entity player, int2 tile)
    {
        var tr = new AITileReader(server);
        var t = new PlaceTarget
        {
            Ref = new PlaceRef { Kind = "tile", X = tile.x, Y = tile.y },
            Label = $"바닥 내용물 ({tile.x},{tile.y})",
            Center = tile,
            ArriveR = AIFacilityLines.GroundTiles,
            AreaR = AIFacilityLines.GroundTiles,
        };
        if (tr.Walkable(tile) && !ObjectOnTile(server, player, tile)) t.Stands.Add(tile);
        else SideStands(tr, AIBody.Pos(server, player), tile, t.Stands);
        return t;
    }

    private static void ReadPickupDrops(World server, Entity player, int2 tile, out List<FacilityDrop> alive, out List<(int2 tile, float2 at, ObjectID item)> takeable, out int aliveKinds)
    {
        string me = AIAgent.Cur?.Name ?? "";
        alive = AIFacilityBook.SpillDropsFor(server, tile.x, tile.y, me);
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        takeable = new List<(int2 tile, float2 at, ObjectID item)>();
        float3 mePos = AIBody.Pos(server, player);
        foreach (var d in alive)
        {
            kinds.Add(d.Item);
            if (AIFacilityBook.CanCarryDrop(server, player, d, out float3 at))
                takeable.Add((AIBody.TileOf(at), at.xz, AIFacilityBook.IdOf(d.Item)));
        }
        aliveKinds = kinds.Count;
        takeable.Sort((a, b) => math.distance(mePos.xz, a.at).CompareTo(math.distance(mePos.xz, b.at)));
    }

    private static void MarkPickupArrived(World server, Entity player, PickupState p)
    {
        if (p == null || p.Arrived) return;
        p.Arrived = true;
        p.StartBag.Clear();
        foreach (var kv in AIBody.InventoryCounts(server, player))
            if (kv.Value > 0) p.StartBag[kv.Key] = kv.Value;
    }

    private static void UpdatePickupCount(World server, Entity player, PickupState p)
    {
        if (p == null || !p.Arrived || p.TrackItems.Count == 0) return;
        var bag = AIBody.InventoryCounts(server, player);
        int gained = 0;
        foreach (var id in p.TrackItems)
        {
            bag.TryGetValue(id, out int nowVal);
            p.StartBag.TryGetValue(id, out int startVal);
            if (nowVal > startVal) gained += nowVal - startVal;
        }
        if (gained > p.Picked) p.Picked = gained;
    }

    private static bool TryWaitPickupTidy(World server, Entity player, PickupState p, float now)
    {
        bool tidyRunning = AIBrain.AutoBagTidyRunningNow();
        bool tidyPending = !p.Pile.TidyWaited && AIBrain.AutoBagTidyPending(server, player);
        if ((tidyRunning || tidyPending) && p.Pile.WaitTidy(now, tidyRunning, startClock: p.Arrived)) return true;
        if (p.Pile.WaitingTidy) p.Pile.ResumeAfterTidy(now);
        return false;
    }

    // Read-only acceptance check for GoalKind.Pickup (never mutates placed-objects.json spills).
    public static string CheckPickup(World server, Entity player, string where)
    {
        if (!AIPlaces.Parse(where, out var r, out _) || r == null || r.Kind != "tile")
            return AIStepRefusal.WhereWords("pickup의 where는 tile:x,y 꼴이어야 함");
        int x = r.X, y = r.Y;
        string me = AIAgent.Cur?.Name ?? "";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sp = AIFacilityBook.MatchSpill(x, y);
        if (sp == null)
        {
            if (AIFacilityBook.WasRecentlyClearedSpill(x, y, nowMs))
                return AIStepRefusal.MetWords($"tile:{x},{y} 둘레 바닥에 남은 상자 내용물이 이미 없음");
            return $"tile:{x},{y}에 기록된 기지 상자 잔존 내용물 줄이 없음(state.world.base_gone 참고)";
        }
        if (sp.ClaimBy != "" && sp.ClaimBy != me)
            return $"tile:{x},{y} 잔존 내용물은 이미 {sp.ClaimBy}가 줍기를 맡고 있음";
        if (AIFacilityBook.IsSpillSureForPlayer(server, player, x, y))
        {
            ReadPickupDrops(server, player, new int2(x, y), out var alive, out var takeable, out int aliveKinds);
            if (alive.Count == 0)
                return AIStepRefusal.MetWords($"tile:{x},{y} 둘레 바닥에 남은 상자 내용물이 이미 없음");
            if (takeable.Count == 0 && !AIBrain.AutoBagTidyPending(server, player) && !AIBrain.AutoBagTidyRunningNow())
                return $"tile:{x},{y} 둘레 바닥에 남은 내용물 {aliveKinds}종 중 가방에 들어갈 자리가 있는 품목이 없음(가방 가득 참)";
        }
        return null;
    }

    internal static DestApproachProbe EvaluatePickupApproach(World server, Entity player, AIObservation o, AIGoal g, string stickyTargetKey)
    {
        var probe = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Pickup) return probe;
        var p = S.Pickup;
        if (p == null || p.Pile.WaitingTidy || p.DoneBlocked || p.NoWayDone) return probe;
        int x = p.Tile.x, y = p.Tile.y;
        string me = AIAgent.Cur?.Name ?? "";
        var sp = AIFacilityBook.MatchSpill(x, y);
        if (sp == null || (sp.ClaimBy != "" && sp.ClaimBy != me)) return probe;
        bool sure = AIFacilityBook.IsSpillSureForPlayer(server, player, x, y);
        if (!sure)
        {
            int steps = ProbeGoRoute(server, player, PickupTileTarget(server, player, p.Tile), 3, out string why);
            probe.Eligible = true;
            probe.DirectNamed = true;
            probe.HasAlternative = false;
            probe.CanActNow = false;
            probe.RouteSteps = steps;
            probe.WalkOnly = false;
            probe.X = x;
            probe.Y = y;
            probe.Prefix = "내용물 줍기 접근";
            probe.TargetLabel = $"바닥 내용물 ({x},{y})";
            probe.TargetKey = $"pickup:{x},{y}";
            probe.RouteWhy = steps < 0 ? why : "";
            return probe;
        }
        ReadPickupDrops(server, player, p.Tile, out var alive, out var takeable, out _);
        if (alive.Count == 0 || takeable.Count == 0) return probe;
        if (InPickupReach(server, player, takeable[0].at))
        {
            probe.Eligible = true;
            probe.DirectNamed = true;
            probe.HasAlternative = false;
            probe.CanActNow = true;
            probe.RouteSteps = 0;
            probe.X = takeable[0].tile.x;
            probe.Y = takeable[0].tile.y;
            probe.Prefix = "내용물 줍기 접근";
            probe.TargetLabel = DropLabel(takeable[0].item, takeable[0].tile);
            probe.TargetKey = $"pickup:drop:{takeable[0].tile.x},{takeable[0].tile.y}";
            return probe;
        }
        string Key(int2 at) => $"pickup:drop:{at.x},{at.y}";
        var tr = new AITileReader(server);
        var seenTiles = new HashSet<int2>();
        int pick = 0, bestSteps = -1;
        string bestWhy = "";
        for (int i = 0; i < takeable.Count; i++)
        {
            if (!seenTiles.Add(takeable[i].tile)) continue;
            int n = ProbeGoRoute(server, player, DropTarget(server, player, tr, takeable[i].tile, takeable[i].at, takeable[i].item), 3, out string w);
            if (n >= 0) { pick = i; bestSteps = n; bestWhy = ""; break; }
            if (seenTiles.Count == 1 || string.Equals(stickyTargetKey, Key(takeable[i].tile), StringComparison.Ordinal)) { pick = i; bestWhy = w; }
        }
        var picked = takeable[pick];
        probe.Eligible = true;
        probe.DirectNamed = true;
        probe.HasAlternative = false;
        probe.CanActNow = false;
        probe.RouteSteps = bestSteps;
        probe.WalkOnly = false;
        probe.X = picked.tile.x;
        probe.Y = picked.tile.y;
        probe.Prefix = "내용물 줍기 접근";
        probe.TargetLabel = DropLabel(picked.item, picked.tile);
        probe.TargetKey = Key(picked.tile);
        probe.RouteWhy = bestSteps < 0 ? bestWhy : "";
        return probe;
    }

    private static bool PickupDone(World server, Entity player, out string text)
    {
        text = "";
        var s = S;
        var p = s.Pickup;
        if (p == null)
        {
            if (!AIPlaces.Parse(AIBrain.Goal?.where, out var pr, out _) || pr == null || pr.Kind != "tile") return false;
            p = s.Pickup = new PickupState { Tile = new int2(pr.X, pr.Y) };
            string initMe = AIAgent.Cur?.Name ?? "";
            foreach (var ov in AIFacilityBook.OverlappingSpills(pr.X, pr.Y, initMe))
                if (ov.Items != null)
                    foreach (var name in ov.Items.Keys)
                    {
                        var id = AIFacilityBook.IdOf(name);
                        if (id != ObjectID.None) p.TrackItems.Add(id);
                    }
        }
        int x = p.Tile.x, y = p.Tile.y;
        string me = AIAgent.Cur?.Name ?? "";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (p.Arrived) UpdatePickupCount(server, player, p);

        var sp = AIFacilityBook.MatchSpill(x, y);
        if (sp == null)
        {
            p.Pile.End();
            if (AIFacilityBook.WasRecentlyClearedSpill(x, y, nowMs) || p.Picked > 0)
            {
                text = p.Picked > 0
                    ? $"tile:{x},{y} 둘레 바닥 잔존 내용물 수거 완료(이번에 {p.Picked}개 주움, 바닥 0종 남음)"
                    : $"tile:{x},{y} 둘레 바닥에 남은 내용물이 이미 없어 수거 완료";
                return true;
            }
            p.DoneBlocked = true;
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.TargetError, $"tile:{x},{y}에 기록된 기지 상자 잔존 내용물 줄이 없음");
            return false;
        }
        if (sp.ClaimBy != "" && sp.ClaimBy != me)
        {
            p.Pile.End();
            if (p.NoWayDone && p.Picked > 0)
            {
                string why = string.IsNullOrEmpty(s.LastWhy?.Detail) ? "갈 길 없음" : s.LastWhy.Detail;
                text = $"tile:{x},{y} 둘레 바닥 잔존 내용물 {p.Picked}개 주움 — {why}";
                return true;
            }
            p.DoneBlocked = true;
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.Stopped, $"tile:{x},{y} 잔존 내용물은 이미 {sp.ClaimBy}가 줍기를 맡고 있음");
            return false;
        }
        bool sure = AIFacilityBook.IsSpillSureForPlayer(server, player, x, y);
        if (!sure)
        {
            if (p.NoWayDone && p.Picked > 0)
            {
                p.Pile.End();
                string why = string.IsNullOrEmpty(s.LastWhy?.Detail) ? "갈 길 없음" : s.LastWhy.Detail;
                text = $"tile:{x},{y} 둘레 바닥 잔존 내용물 {p.Picked}개 주움 — {why}";
                return true;
            }
            return false;
        }

        ReadPickupDrops(server, player, p.Tile, out var alive, out var takeable, out int leftKinds);
        if (alive.Count == 0)
        {
            p.Pile.End();
            AIFacilityBook.CloseEmptySpills(server, player, x, y, me, targetConfirmedEmpty: true);
            text = p.Picked > 0
                ? $"tile:{x},{y} 둘레 바닥 잔존 내용물 수거 완료(이번에 {p.Picked}개 주움, 바닥 0종 남음)"
                : $"tile:{x},{y} 둘레 바닥에 남은 내용물이 이미 없어 수거 완료";
            return true;
        }

        float dist = math.distance(AIBody.Pos(server, player).xz, (float2)p.Tile);
        if (!p.Arrived && dist <= AIFacilityLines.GroundTiles + 2)
            MarkPickupArrived(server, player, p);
        if (p.NoWayDone)
        {
            p.Pile.End();
            string why = string.IsNullOrEmpty(s.LastWhy?.Detail) ? "갈 길 없음" : s.LastWhy.Detail;
            text = $"tile:{x},{y} 둘레 바닥 잔존 내용물 {p.Picked}개 주움 — {why}(바닥에 {leftKinds}종 남음)";
            return true;
        }

        float now = Time.realtimeSinceStartup;
        if (takeable.Count == 0)
        {
            if (TryWaitPickupTidy(server, player, p, now)) return false;
            p.Pile.End();
            if (p.Picked > 0)
            {
                text = $"tile:{x},{y} 둘레 바닥 잔존 내용물 {p.Picked}개 주움 — 가방이 가득 차 중단(바닥에 {leftKinds}종 남음)";
                return true;
            }
            p.DoneBlocked = true;
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.Stopped, $"tile:{x},{y} 둘레 바닥에 남은 내용물 {leftKinds}종 중 가방에 들어갈 자리가 없음(가방 가득 참)");
            return false;
        }

        if (p.Pile.WaitingTidy) p.Pile.ResumeAfterTidy(now);
        if (!p.Arrived) return false;
        bool nearTakeable = InPickupReach(server, player, takeable[0].at);
        string over = p.Pile.Look(now, takeable.Count, nearTakeable);
        if (over == null) return false;
        p.Pile.End();
        if (p.Picked > 0)
        {
            text = $"tile:{x},{y} 둘레 바닥 잔존 내용물 {p.Picked}개 주움 — {over}(바닥에 {leftKinds}종 남음)";
            return true;
        }
        p.DoneBlocked = true;
        s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.Stopped, $"tile:{x},{y} 둘레 바닥 잔존 내용물 줍기 불가 — {over}");
        return false;
    }

    private static void PickupCandidates(World server, Entity player, AIObservation o, string curKey, List<AICandidate> res)
    {
        var s = S;
        var p = s.Pickup;
        if (p == null || p.DoneBlocked || p.NoWayDone) return;
        if (AIBrain.DestApproachOn) return;
        int x = p.Tile.x, y = p.Tile.y;
        string me = AIAgent.Cur?.Name ?? "";
        var sp = AIFacilityBook.MatchSpill(x, y);
        if (sp == null) { p.Pile.End(); AIGoals.CheckSoon(); return; }
        if (sp.ClaimBy != "" && sp.ClaimBy != me)
        {
            p.Pile.End();
            p.DoneBlocked = true;
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.Stopped, $"tile:{x},{y} 잔존 내용물은 이미 {sp.ClaimBy}가 줍기를 맡고 있음");
            return;
        }
        bool sure = AIFacilityBook.IsSpillSureForPlayer(server, player, x, y);
        if (!sure)
        {
            if (p.Pile.WaitingTidy) p.Pile.ResumeAfterTidy(Time.realtimeSinceStartup);
            Go(server, player, curKey, PickupTileTarget(server, player, p.Tile), $"tile:{x},{y} 바닥 잔존 내용물을 확인하고 주우려고", res);
            return;
        }
        ReadPickupDrops(server, player, p.Tile, out var alive, out var takeable, out int leftKinds);
        if (alive.Count == 0) { p.Pile.End(); AIGoals.CheckSoon(); return; }
        float dist = math.distance(AIBody.Pos(server, player).xz, (float2)p.Tile);
        if (!p.Arrived && dist <= AIFacilityLines.GroundTiles + 2)
            MarkPickupArrived(server, player, p);
        float now = Time.realtimeSinceStartup;
        if (takeable.Count == 0)
        {
            if (TryWaitPickupTidy(server, player, p, now)) return;
            UpdatePickupCount(server, player, p);
            if (p.Picked > 0) { p.Pile.End(); AIGoals.CheckSoon(); return; }
            p.Pile.End();
            p.DoneBlocked = true;
            s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.Stopped, $"tile:{x},{y} 둘레 바닥에 남은 내용물 {leftKinds}종 중 가방에 들어갈 자리가 없음(가방 가득 참)");
            return;
        }
        if (p.Pile.WaitingTidy) p.Pile.ResumeAfterTidy(now);
        int went = GoPickUp(server, player, curKey, takeable, res, maxTries: takeable.Count);
        if (went >= 0) return;
        UpdatePickupCount(server, player, p);
        if (p.Picked > 0)
        {
            p.Pile.End();
            p.NoWayDone = true;
            AIGoals.CheckSoon();
            return;
        }
        p.Pile.End();
        p.DoneBlocked = true;
        string why = string.IsNullOrEmpty(s.LastWhy?.Detail) ? $"tile:{x},{y} 둘레 바닥 잔존 내용물로 갈 길 없음" : s.LastWhy.Detail;
        s.LastWhy = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.NoRoute, $"tile:{x},{y} 둘레 바닥 잔존 내용물 줍기 불가 — {why}");
        s.LastWhyNoWay = true;
    }

    // 공용생활 3 (I1 · N4, 커밋 8; craftscript on): placing a crafting station inside the shared base, decided by the upper LLM on report
    // #n — when a station of that kind that report's team.base did not show (AIShare.ShownFor: the snapshot bound to the plan) is in
    // the shared base now and not busy, it is not placed (one fewer per such station, none when it covers the count): the step ends
    // with the skip words and the plan goes on; the bag's station stays. No snapshot, a host goal, outside the base, a chest or a
    // pot: placed as before (AIShareBoard.PlaceCheck). Checked before the first one of this goal goes down, at most every 2 s.
    // 상자분류정리 K3 (3-2 · 3-5, chestsort.on only): a chest waits for another member's placing at its base, before the station check — B9's
    // spot is t (Target), a skip wins. A judged decision is held for the goal (ChestPlaceHold): the skip stays. 검수 review-k34 A2: a held
    // go renews its base's '놓는 중' every 2 s while the goal has chests to place (ChestsLeft); another member holding it now turns it into a
    // skip. Returns the skip words (the goal ends with them; the event once), else null (the station check follows)
    // review-k34b N1: the place goal's chest skill starts (PlaceSkill.Start) — the held go renews its mark once more; lost to another member:
    // false and why (the held decision becomes that skip, so the goal's next check ends with it). Nothing held / not a go: true (as before)
    internal static bool ChestSkillStart(out string why)
    {
        why = "";
        try
        {
            var g = AIBrain.Goal; var s = S;
            var held = s.ChestHold.Held(g);
            if (held == null || !held.Checked || !held.Allow || AIShare.ChestPlacingRenew(held)) return true;
            bool host = !(g.source ?? "").StartsWith("llm:", StringComparison.Ordinal);
            var lost = AIChestSortPlan.PlacingLost(held, g.item.ToString(), host, PlacedSinceStart(g.item), g.count);
            s.ChestHold.Put(g, lost);
            AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: {lost.Log} at the skill start ({g.source})");
            AIPlanner.AddEventRecord(EventRecord.StorageChestPlace(lost.Fact, host ? "host" : ""), force: true);
            if (host) AIPlanner.NoteChestHostEvent();
            why = lost.Why;
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("place: chest skill start check failed (placed as before)", e); return true; }
    }

    // one more of the goal's chests in the bag, or on the ground where it picks it up first (GoDrop)
    private static bool ChestToPlace(World server, Entity player, AIGoal g, PlaceTarget t)
    {
        return AIBody.InventoryCounts(server, player).TryGetValue(g.item, out int have) && have > 0 || DropCount(server, g.item, t) > 0;
    }
    // a chest just put down (not noted as placed yet) leaves the running place goal with more of them to place
    internal static bool ChestsLeftAfterOne(World server, Entity player, ObjectID item)
    {
        var g = AIBrain.Goal;
        return g.kind == GoalKind.Place && g.item == item && PlacedSinceStart(g.item) + 1 < g.count && ChestToPlace(server, player, g, Target(server, player, out _));
    }
    // the base the place goal's chest check let it place in: "" when it is passed over or outside every base, null while it is not asked yet
    internal static string ChestPlaceBase(AIGoal g)
    {
        var d = S.ChestHold.Held(g);
        return d == null ? null : d.Checked && d.Allow ? d.BaseId : "";
    }

    // the goal still has chests to place: none is down yet, or fewer than its count with one left (a shape: its batch places them)
    private static bool ChestsLeft(World server, Entity player, AIGoal g, PlaceTarget t)
    {
        int down = PlacedSinceStart(g.item);
        return down == 0 || t.Shape == null && down < Math.Max(1, g.count) && ChestToPlace(server, player, g, t);
    }

    // Non-mutating counterpart of ChestSkip for approach probes: mirrors skip conditions without writing
    // ChestHold, ChestAskAt, StorageChestPlace events or ChestTaken/placing marks.
    private static bool WouldChestSkipReadOnly(World server, Entity player, AIGoal g, PlaceTarget t)
    {
        var s = S;
        try
        {
            var d = s.ChestHold.Held(g);
            if (d == null || !d.Checked) d = AIShare.ChestPlaceCheck(server, g, t.Center.x, t.Center.y, readOnly: true);
            else if (Time.realtimeSinceStartup - s.ChestAskAt >= 2f && d.Allow && ChestsLeft(server, player, g, t) && !AIShare.CanRenewChestPlacingReadOnly(d)) return true;
            return d != null && d.Checked && !d.Allow;
        }
        catch { return false; }
    }

    private static string ChestSkip(World server, Entity player, AIGoal g, PlaceTarget t)
    {
        var s = S;
        try
        {
            float now = Time.realtimeSinceStartup;
            var held = s.ChestHold.Held(g);
            if (held == null || now - s.ChestAskAt >= 2f)
            {
                s.ChestAskAt = now;
                bool host = !(g.source ?? "").StartsWith("llm:", StringComparison.Ordinal);
                var cd = s.ChestHold.Ask(g, () => AIShare.ChestPlaceCheck(server, g, t.Center.x, t.Center.y));
                bool fresh = !ReferenceEquals(cd, held);
                if (cd != null && cd.Checked)
                {
                    if (fresh) { AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: {cd.Log} ({g.source})"); AIShare.ChestTaken(cd); }
                    else if (cd.Allow && ChestsLeft(server, player, g, t) && !AIShare.ChestPlacingRenew(cd))
                    {
                        cd = AIChestSortPlan.PlacingLost(cd, g.item.ToString(), host, PlacedSinceStart(g.item), g.count);
                        s.ChestHold.Put(g, cd); fresh = true;
                        AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: {cd.Log} ({g.source})");
                    }
                    if (fresh && !cd.Allow)
                    {
                        AIPlanner.AddEventRecord(EventRecord.StorageChestPlace(cd.Fact, host ? "host" : g.source), force: true);
                        if (host) AIPlanner.NoteChestHostEvent();
                    }
                }
            }
            var d = s.ChestHold.Held(g);
            return d != null && d.Checked && !d.Allow ? d.Why : null;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("place: chest check failed (placed as before)", e); }
        return null;
    }

    private static string ShareSkip(World server, Entity player, AIGoal g, PlaceTarget t)
    {
        var s = S;
        bool chestSort = AITestSwitches.ChestSortActive;   // 상자분류정리 K3 (3-2): chests too — a shape place of a chest as well
        if (chestSort && g != null && t != null && t.Shape != null) return ChestSkip(server, player, g, t);
        if (g == null || t == null || t.Shape != null) return null;
        if (ReferenceEquals(s.ShareGoal, g) && s.ShareSkip != null) return s.ShareSkip;
        float now = Time.realtimeSinceStartup;
        if (ReferenceEquals(s.ShareGoal, g) && now - s.ShareAt < 2f) return null;
        bool first = !ReferenceEquals(s.ShareGoal, g);
        if (first) s.ShareCount0 = g.count;   // the count as decided (a cut is not cut again)
        s.ShareGoal = g; s.ShareAt = now; s.ShareSkip = null;
        if (chestSort) { string cs = ChestSkip(server, player, g, t); if (cs != null) { s.ShareSkip = cs; return cs; } }
        foreach (var p in s.Placed) if (p.item == g.item && p.t >= s.Start) return null;   // already placing: decided
        if (AIFacilityBook.PutsBack(g.item, t.Center) >= Math.Max(1, s.ShareCount0)) return null;   // each is one that stood: none more than there were
        try
        {
            string kind = g.item.ToString();
            bool host = !(g.source ?? "").StartsWith("llm:", StringComparison.Ordinal);
            var shown = AIShare.ShownFor(g.source, kind);
            // §11 여러 기지: the place is checked inside any base, against the stations of the base it places in (a furnace in another
            // base does not stand in for this one) — the report's snapshot of that base too
            var nowOfKind = AIShare.StationsOfKind(kind).FindAll(b => AIShare.SameBase(b.X, b.Y, t.Center.x, t.Center.y));
            if (shown != null) shown = new List<string>(shown).FindAll(k => !AISmeltRules.TryStationTile(k, out int kx, out int ky) || AIShare.SameBase(kx, ky, t.Center.x, t.Center.y));
            var d = AIShareBoard.PlaceCheck(kind, s.ShareCount0, IsSharedBaseFacility(server, g.item), host, AIShare.InSharedBase(t.Center.x, t.Center.y), AIShareBoard.ReportOf(g.source), shown, nowOfKind, AIPlanner.StationIntentCredit(g.source, kind, t.Center.x, t.Center.y));   // 시설 계획 겹침: less what the answer's filter counted
            if (first || !d.Go) AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: {(d.Go ? "PLACE-CHECK go" : "PLACE-SKIP")} {kind} ({g.source}): {d.Log}");
            if (!d.Go) { s.ShareSkip = d.Text; return d.Text; }
            if (d.Count < Math.Max(1, g.count) && d.Text != "")
            {
                AIPlayerSpikeMod.Log($"PLACEGOAL {AIAgent.Cur.Name}: {d.Text}");
                var idleCoords = d.NewIdle.ConvertAll(x => (x.Kind ?? "", x.X, x.Y));
                AIPlanner.AddEventRecord(EventRecord.StorageStationPlaceReduced(d.StationKind, d.OrigCount, d.Count, d.ReportId, idleCoords, g.source), force: false);
                g.count = d.Count;
            }
            else if (s.ShareCount0 > 0 && d.Go && d.Count > g.count) g.count = d.Count;   // the idle station got busy again: back to the count as decided
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("place: share check failed (placed as before)", e); }
        return null;
    }

    // ------------------------------------------------------------------ report (§2.6)

    // a station that crafts things (not a cooking pot, a boss statue / altar / shrine, or one that only cooks food); a statue / altar
    // named a workbench or crafting station is one (VoidAltarWorkbench, PassageCraftingStatue)
    internal static bool IsCraftStation(World server, ObjectID id)   // 공용생활: AIShare reads it for the board too
    {
        string n = id.ToString();
        bool decor = (n.Contains("Statue") || n.Contains("Altar") || n.Contains("Shrine")) && !n.Contains("Workbench") && !n.Contains("Crafting");
        if (AICook.IsPotItem(server, id) || decor) return false;
        foreach (var r in AICraft.PrefabRecipes(server, id)) if (!AICook.IsCookedFood(server, r, 0)) return true;
        return false;
    }

    internal struct FacilityFlags
    {
        public bool IsCraftStation;
        public bool IsMaintenance;
        public bool IsPowerSource;
        public bool RequiresElectricity;
        public bool WalkablePower;
        public PowerRole PowerRole;
        public bool IsShared => AIFacilityRules.IsSharedBaseFacility(IsCraftStation, IsMaintenance, IsPowerSource);
    }

    private static readonly Dictionary<ObjectID, FacilityFlags> _facilityCache = new Dictionary<ObjectID, FacilityFlags>();

    // Evaluates and caches ECS-derived facility flags once the game database is loaded; returns false without caching while DB is unavailable.
    internal static bool TryGetFacilityFlags(World server, ObjectID id, out FacilityFlags flags)
    {
        flags = default;
        if (id == ObjectID.None) return true;
        if (_facilityCache.TryGetValue(id, out flags)) return true;
        if (server == null || !server.IsCreated) return false;
        ObjectInfo info = PugDatabase.GetObjectInfo(id, 0);
        if (info == null || !AICook.IsDbReady(server)) return false;

        var em = server.EntityManager;
        Entity prefab = AIGameData.PrimaryPrefab(em, id, 0);
        bool isPlaceable = info.objectType == ObjectType.PlaceablePrefab;

        bool hasElectricity = prefab != Entity.Null && em.HasComponent<Pug.Automation.ElectricityCD>(prefab);
        int sourceEnergy = 0;
        bool isLever = false;
        bool requiresElectricity = false;
        if (hasElectricity)
        {
            var elec = em.GetComponentData<Pug.Automation.ElectricityCD>(prefab);
            sourceEnergy = elec.sourceEnergy;
            isLever = elec.blocksElectricityOnSpecificVariation;
            requiresElectricity = elec.ShouldDisplayedRequireElectricity();
        }

        bool hasCrafting = prefab != Entity.Null && em.HasComponent<CraftingCD>(prefab);
        int craftingType = hasCrafting ? (int)em.GetComponentData<CraftingCD>(prefab).craftingType : -1;
        int recipeCount = AICraft.PrefabRecipes(server, id).Count;

        bool isPowerSource = AIFacilityRules.IsPowerSource(isPlaceable, hasElectricity, sourceEnergy, isLever);
        bool walkablePseudo = prefab != Entity.Null && em.HasComponent<PseudoTileCD>(prefab) && em.GetComponentData<PseudoTileCD>(prefab).tileType.IsWalkableTile();
        bool walkablePower = (isPowerSource || hasElectricity) && (walkablePseudo || AIFacilityRules.WalkablePowerByName(id.ToString()));

        flags = new FacilityFlags
        {
            IsCraftStation = IsCraftStation(server, id),
            IsMaintenance = AIFacilityRules.IsMaintenance(isPlaceable, hasCrafting, craftingType, recipeCount),
            IsPowerSource = isPowerSource,
            RequiresElectricity = requiresElectricity,
            WalkablePower = walkablePower,
            PowerRole = AIFacilityRules.PowerRoleOf(true, isPowerSource, requiresElectricity),
        };
        _facilityCache[id] = flags;
        return true;
    }

    internal static bool TryIsSharedBaseFacility(World server, ObjectID id, out bool shared)
    {
        shared = false;
        if (!TryGetFacilityFlags(server, id, out var flags)) return false;
        shared = flags.IsShared;
        return true;
    }

    internal static bool IsPowerSourceFacility(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) && flags.IsPowerSource;

    internal static bool IsMaintenanceFacility(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) && flags.IsMaintenance;

    internal static bool IsSharedBaseFacility(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) && flags.IsShared;

    internal static bool RequiresElectricity(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) && flags.RequiresElectricity;

    internal static PowerRole PowerRoleOf(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) ? flags.PowerRole : PowerRole.Unknown;

    internal static bool IsWalkablePower(World server, ObjectID id)
        => TryGetFacilityFlags(server, id, out var flags) && flags.WalkablePower;

    // Visible power-source facilities, kept separate from AICraft.StationsInView so crafting never treats them as craft stations.
    internal static List<AICraft.Station> PowerFacilitiesInView(World server, Entity player)
    {
        var res = new List<AICraft.Station>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<Pug.Automation.ElectricityCD>(),
                ComponentType.ReadOnly<ObjectDataCD>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(),
            },
            None = new[] { ComponentType.ReadOnly<PlayerGhost>() },
        }))
        using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                var e = ents[i];
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                var id = em.GetComponentData<ObjectDataCD>(e).objectID;
                if (!IsPowerSourceFacility(server, id)) continue;
                float3 p = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                res.Add(new AICraft.Station { entity = e, id = id, pos = p, dist = math.distance(me.xz, p.xz) });
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }
}

// Several tiles of one item in order (a place goal's rect / line, §2.11): PlaceSkill on each tile from a stand next to it
// (the stand rule of the place options), a tile that already holds the item is skipped. Ends: all placed (Done), the
// bag ran out (Failed, how far it got), a tile that does not take (Failed: which and why). The loop of EdgeFillSkill
// without the edge's meaning (the closing tile, the inside stand) — the place options' facts say what a tile does.
public class PlaceTilesSkill : AISkill
{
    private readonly ObjectID _item;
    private readonly List<int2> _tiles;
    private int _i, _done;
    private PlaceSkill _cur;
    private readonly List<string> _log = new List<string>();
    public PlaceTilesSkill(ObjectID item, List<int2> tiles)
    {
        Name = "여러 칸 놓기"; _item = item; _tiles = tiles ?? new List<int2>();
        if (_tiles.Count > 0) SetWorkKey($"placetiles:{item}@{_tiles[0].x},{_tiles[0].y}", FailureWorkKeyFact.AtTile($"placetiles:{item}@#,#", _tiles[0].x, _tiles[0].y));
        else SetWorkKey($"placetiles:{item}", FailureWorkKeyFact.Plain($"placetiles:{item}"));
    }

    public override bool Start(World server, Entity player, float now)
    {
        if (_tiles.Count == 0) { Status = SkillStatus.Failed; Reason = "놓을 칸이 없음"; return false; }
        Facts.Add($"{_item} x{_tiles.Count}: [{string.Join(" ", _tiles.ConvertAll(t => $"({t.x},{t.y})"))}]");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        ObjectInfo info = PugDatabase.GetObjectInfo(_item, 0);
        bool isTilemap = info != null && AIPlaceSpot.IsTilemapItem(server, _item);
        while (_cur == null)
        {
            if (_i >= _tiles.Count) return Finish(SkillStatus.Done, $"{_item} {_done}칸 놓음({string.Join(", ", _log)})");
            int2 t = _tiles[_i];
            bool has = isTilemap ? tr.Layers(t).Exists(l => l.tileType == info.tileType) : AIPlaceSpot.EntityOn(server, _item, t, new int2(1, 1), null) != Entity.Null;
            if (has) { _i++; _log.Add($"({t.x},{t.y}) 이미 있음"); continue; }
            AIBody.InventoryCounts(server, player).TryGetValue(_item, out int have);
            if (have <= 0) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"재료 떨어짐: {_tiles.Count}칸 중 {_done}칸 놓음, 남은 {_tiles.Count - _i}칸(다음 ({t.x},{t.y}))", "재료 떨어짐: #칸 중 #칸 놓음, 남은 #칸(다음 (#,#))", $"({t.x},{t.y})"));
            _cur = new PlaceSkill(_item, t);
            // 검수 F4: a tile that does not take is skipped (named with why for the goal's end / stall), the rest go on
            if (!_cur.Start(server, player, now))
            {
                var cur = _cur; _cur = null;
                string why = cur.Reason; bool tileFault = cur.TileFault || cur.BodyBlocked;
                // 재검수 N2: a cause that is not the tile (the bag, the hand slot) ends the batch instead of skipping every tile
                if (AIPlaces.OnTileStartFail(tileFault) == AIPlaces.TileStartFail.Stop)
                {
                    try { AIPlaceGoal.NoteStop(why); } catch (Exception e) { AIPlayerSpikeMod.LogError("place: note stop failed", e); }
                    return Finish(SkillStatus.Failed, Carry(cur, "멈춤: ", $"; {_tiles.Count}칸 중 {_done}칸 놓은 뒤", "멈춤: ", "; #칸 중 #칸 놓은 뒤"));
                }
                Skip(t, why); continue;
            }
            _cur.StartTime = now;
        }
        var bi = _cur.Tick(server, player, now);
        if (_cur.Status == SkillStatus.Running) return bi;
        var r = _cur; _cur = null; r.Cleanup(server);
        int2 tt = _tiles[_i];
        AIPlayerSpikeMod.Log($"SKILL {Name}: ({tt.x},{tt.y}) {r.Status}: {r.Reason}");
        if (r.Status == SkillStatus.Done) { _done++; _i++; _log.Add($"({tt.x},{tt.y})"); return BodyInput.Idle; }
        Skip(tt, r.Reason);
        return BodyInput.Idle;
    }

    private void Skip(int2 t, string why)
    {
        _i++; _log.Add($"({t.x},{t.y}) 건너뜀");
        try { AIPlaceGoal.NoteSkip(t, why); } catch (Exception e) { AIPlayerSpikeMod.LogError("place: note skip failed", e); }
    }

    public override void Cleanup(World server) { if (_cur != null) { _cur.Cleanup(server); _cur = null; } }
}
