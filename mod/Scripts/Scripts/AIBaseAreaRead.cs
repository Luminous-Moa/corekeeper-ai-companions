// AIBaseAreaRead — 기지범위LLM S2 (설계 2026-11-14-기지범위LLM design.md 3.1, 6장 4, 7장, 8장 S2 줄): the game read of the
// area-input v1 round the world's main base, and the TEST ONLY command that writes it (behind AIPlayers/testcmds.on):
//   /ai basearea dump [r]   the main base AIBase uses (the host's, else the core (0,0)), the window of radius r (default
//                           AIBaseAreaMap.Radius 64; when the base's clues reach the window's edge (AIBaseAreaMap.NeedsWider) it
//                           reads once more at AIBaseAreaMap.WideRadius 96; a given r is read alone). Writes
//                           AIPlayers\<world>\basearea-dump-<yyyyMMdd-HHmmss>-r<r>.json (area-input v1 + the field "dump": the load
//                           verdict, the zones, the costs, the scene diagnosis, the kinds) and beside it the same name .txt (the
//                           judge prompt of S1, AIBaseAreaMap.Prompt). One chat line: tiles, zones, unloaded share, the file.
// Changes no behaviour: only this command starts a read; AIPlayerSpikeMod.Update carries a started one on (Frame, right after
// AITestControl.Frame: rows a frame by a time budget, AIBaseAreaScan.BudgetMs) and does nothing without one.
// S4 C4 (design-s4.md 5장, 2026-11-15): one read for both — the dump and (C5) the judge's read (Read with a function called when
//   the window is read: the area-input finished on the game thread, timed as basearea.finish); the zones, the verdict, the
//   prompt and the dump text are made on a worker thread (AIBaseAreaMap.Build and the rest are Core, the input does not change
//   after Finish); testcmds.on stops a dump only; the rail tiles go into area-input rails (Core AreaReadJob); the frame costs are
//   AIFrameProf sections basearea.read · basearea.objects · basearea.finish. One read at a time.
// The exception to 'only the tiles the character saw' (사용자 결정): every loaded tile of the window is read; a tile whose sub map
// is not loaded is '?' and counted (unloaded); the verdict of 설계 7장 (AIBaseAreaMap.CanJudge) is written into the file, which is
// written whatever it says.
// Player.log lines start with "BASEAREA": start (objects, scenes and their ms, the scene diagnosis of 설계 6장 4), one line per
// read frame (rows, cells, ms), built (zones, verdict, build ms), dump (the chat line and the path); beds one line each (S0 5).
// The rules (codes, kinds, the frame split, the dump text) are Core/AIBaseAreaScan.cs (core-tests BASEAREAREAD).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIBaseAreaRead
{
    public const int MinRadius = 8, MaxRadius = 128;

    private sealed class Run
    {
        public World server; public AIAgent agent; public Entity player;
        public AreaReadJob job; public bool autoWider; public bool mainSet;
        public AIBaseAreaScan.DumpInfo info;
        public bool hasHost; public int2 host;
        public readonly List<TileCD> layers = new List<TileCD>(8);
        public System.Threading.Tasks.Task<string> write; public string summary;
        public bool dump = true;                         // S4 C4: the test dump (testcmds.on); false: a read for done (C5)
        public Action<AreaInput, AreaReadJob> done;      // called on the game thread when the window is read (not a dump); (null, job) when the read stopped (C4 검수 M1)
        public bool at; public string atId; public int2 atXY;   // C4 검수 낮음 1: the judgement's base (id, x, y), not WorldBase() of the moment
        public string built;                             // the built line (made on the worker thread, logged on the game thread)
        public bool mask;                                // 기지범위 v2 (B2): the tiles past every Start circle masked '?' at the end (AIBaseAreaScan.MaskUnloaded)
        public List<LoadCircle> circles;                 // 기지범위 v2 검수 중요 1: the load circles taken in the frame the objects were read (Start) — the mask's, not the end's
    }
    /// <summary>S4 C4: a read is going on (the dump's or a judgement's): one at a time.</summary>
    public static bool Busy => _run != null;
    /// <summary>
    /// S4 C4 (C5 calls it): read the window of radius r round the judgement's base (baseId, x, y — the job's, C4 검수 낮음 1) — the
    /// objects and scenes now (this frame), the tiles over the next frames; done gets the finished area-input and the job on the game
    /// thread (it builds the map off it), or (null, job) when the read stopped (the world changed, an error: C4 검수 M1 — the caller
    /// hands JudgeFlow MapRead(job, null) and it waits again). No testcmds.on needed, no character scope: player is the entity the
    /// recipe catalogue is read from (AIBaseArea.ReadPlayer: the host's, else a joined member's), readerId names it in the log, ownDoors
    /// are the door tiles told as owndoor (the joined members' doors). false (why), nothing started, when a read already goes on (the
    /// dump: the caller tries again later, 검수 낮음 3).
    /// </summary>
    public static bool Read(World server, Entity player, string readerId, HashSet<int2> ownDoors, string baseId, int x, int y, int r, Action<AreaInput, AreaReadJob> done, out string why, bool mask = false)
    {
        why = "";
        if (_run != null) { why = $"기지 범위 읽기가 이미 도는 중(r={_run.job.R})"; return false; }
        if (r < MinRadius || r > MaxRadius) { why = $"r는 {MinRadius}~{MaxRadius}"; return false; }
        if (!Start(server, player, r, false, out why, baseId, new int2(x, y), readerId, ownDoors, false)) return false;
        _run.dump = false; _run.done = done; _run.mask = mask;
        // 기지범위 v2 검수 중요 1: the circles of this frame — the one Start just read the objects in; the mask at the end uses these
        // (a tile that came into a circle while the rows were read has its terrain but not its objects: it stays '?')
        if (mask)
        {
            try { _run.circles = AIBaseStockReader.Circles(server); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: the read's load circles failed", e); _run.circles = null; }
        }
        return true;
    }
    private static Run _run;
    private static string[] _setNames;

    private static void Log(string s) => AIPlayerSpikeMod.Log("BASEAREA " + s);
    private static double Ms() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    private static string F2(double v) => AIFmt.F(v, 2);

    public const string Usage = "[시험용] 사용법: /ai basearea dump [r] (judge · show · set · fallback · clear · reload: AIBaseArea) — 본 기지 둘레 r칸(기본 64, 창 끝 단서면 96 한 번 더)을 읽어 AIPlayers\\<월드>\\basearea-dump-<시각>-r<r>.json · .txt로 씀";

    public static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        if (sub != "dump") { AIBaseArea.Command(server, player, parts); return; }   // S4 C5: judge · show · set · fallback · clear · reload (AIBaseArea)
        if (_run != null) { AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 읽기가 이미 도는 중(r={_run.job.R}, 줄 {_run.job.NextRow}/{_run.job.N})"); return; }
        int r = AIBaseAreaMap.Radius; bool auto = true;
        if (parts.Length >= 4)
        {
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out r) || r < MinRadius || r > MaxRadius) { AIPlayerSpikeMod.Reply(Usage + $" (r는 {MinRadius}~{MaxRadius})"); return; }
            auto = false;
        }
        if (!Start(server, player, r, auto, out string why, dump: true)) AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 읽기 못 함: {why}");
    }

    // the objects and the scenes now (this frame; owndoor: ownDoors, or the scope member's own doors when none is given — the dump),
    // the tiles from the next frame on (Frame). dump: the test command (its chat lines)
    private static bool Start(World server, Entity player, int r, bool autoWider, out string why, string atId = null, int2? atXY = null, string readerId = null, HashSet<int2> ownDoors = null, bool dump = false)
    {
        why = "";
        string world = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(world)) { why = "월드 id 없음"; return false; }
        if (server == null || !server.IsCreated) { why = "서버 월드 없음"; return false; }
        if (!TileTypesMatch(out string tt)) { why = "칸 종류 표가 게임과 다름: " + tt; Log("refused: tile type table differs from the game's: " + tt); return false; }
        var em = server.EntityManager;
        var mb = AIBase.WorldBase();
        int2 b = atXY ?? (mb.set ? new int2(mb.x, mb.y) : int2.zero);
        var job = new AreaReadJob(world, b.x, b.y, r);
        var info = new AIBaseAreaScan.DumpInfo { member = readerId ?? AIAgent.Cur.Id, job = job };
        var tr = new AITileReader(server);

        double t0 = Ms();
        // 검수 반영 높음 1: the recipe catalogue (hand recipes + every station's list; built once per world, logged by itself)
        var craftable = AIObjects.Craftable(server, player);
        info.craftableCatalog = craftable.Count;
        Objects(server, em, tr, b, r, job, info.diag, craftable, ownDoors);
        info.objectsMs = Ms() - t0;
        AIFrameProf.Add("basearea.objects", info.objectsMs);
        t0 = Ms();
        Scenes(em, b, r, job, info.diag);
        info.scenesMs = Ms() - t0;

        var run = new Run { server = server, agent = AIAgent.InScope, player = player, job = job, autoWider = autoWider, mainSet = mb.set, info = info, at = atXY.HasValue, atId = atId, atXY = b };
        Entity h = AIBody.HostEntity(server);
        if (h != Entity.Null && em.Exists(h) && em.HasComponent<LocalTransform>(h)) { run.hasHost = true; run.host = AIBody.TileOf(em.GetComponentData<LocalTransform>(h).Position); }
        _run = run;
        Log($"start r={r} ({job.N}x{job.N}) base ({b.x},{b.y}) {(mb.set ? "the main base" : "the core (no main base set)")}{(autoWider ? $", wider r={AIBaseAreaMap.WideRadius} once if the clues reach the edge" : "")}; host {(run.hasHost ? $"({run.host.x},{run.host.y})" : "none")}; objects {job.Objects.Count} in {F2(info.objectsMs)} ms, scenes {job.Scenes.Count} in {F2(info.scenesMs)} ms on the game thread; craftable catalog {craftable.Count} ids; {info.diag.Line(r)}");
        if (job.Scenes.Count > 0) Log("scenes near: " + string.Join(" ", job.Scenes.ConvertAll(s => $"{s.name}@({s.x},{s.y})")));
        if (dump) AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 읽기 시작 r={r}: 기지 ({b.x},{b.y}) 둘레 {job.N}x{job.N}칸을 여러 프레임에 나누어 읽음(물체 {job.Objects.Count}개)");
        return true;
    }

    // AIEdge.ObjectsInWindow (the same objects BuildGrid lists) in this window, each with the facts of its kind (AIBaseAreaScan.Kind),
    // its scene mark (CustomSceneObjectCD) and an owner mark (ClaimedByPlayerGuidCD.isClaimed); the spawn pad and the respawn point too
    private static void Objects(World server, EntityManager em, AITileReader tr, int2 b, int r, AreaReadJob job, AreaSceneDiag d, HashSet<ObjectID> craftable, HashSet<int2> ownDoors)
    {
        var list = AIEdge.ObjectsInWindow(server, b, r, (e, info, mo) =>
        {
            var od = em.GetComponentData<ObjectDataCD>(e);
            bool scene = em.HasComponent<CustomSceneObjectCD>(e);
            bool bed = em.HasComponent<BedCD>(e);
            bool claimCd = em.HasComponent<ClaimedByPlayerGuidCD>(e);
            bool claimed = claimCd && em.GetComponentData<ClaimedByPlayerGuidCD>(e).isClaimed;
            bool growing = em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e);
            bool tilled = false;
            if (growing && mo.tiles.Count > 0) { tr.Read(new int2(mo.tiles[0].x, mo.tiles[0].y), out AITileReader.Cell c); tilled = c.HasDug; }
            var o = new AreaObject { id = mo.name, kind = AIBaseAreaScan.Kind(mo.kind, info.objectType == ObjectType.PlaceablePrefab, bed, growing, tilled, AIBaseAreaScan.IsPlanterName(mo.name), craftable.Contains(od.objectID)), scene = scene, claimed = claimed };
            o.tiles.AddRange(mo.tiles);
            job.Objects.Add(o);
            if (scene) d.sceneObjectsInWindow++;
            if (bed)
            {
                d.beds++; if (claimCd) d.bedsWithClaim++; if (claimed) d.bedsClaimed++;
                (int x, int y) t = mo.tiles.Count > 0 ? mo.tiles[0] : (0, 0);
                Log($"bed {mo.name} ({t.x},{t.y}) kind={o.kind} scene={scene} ClaimedByPlayerGuidCD={claimCd} claimed={claimed}");
            }
        }, ownDoors != null ? t => ownDoors.Contains(t) : (Func<int2, bool>)null);
        foreach (var mo in list)
            if (mo.kind == "spawnpad" || mo.kind == "respawn") { var o = new AreaObject { id = mo.name, kind = mo.kind }; o.tiles.AddRange(mo.tiles); job.Objects.Add(o); }
    }

    // 설계 6장 4: the CustomSceneCD entities (name, place) — those with LocalTransform within r + SceneNear go into scenes[];
    // the counts are the diagnosis line (how many, how many with LocalTransform)
    private static void Scenes(EntityManager em, int2 b, int r, AreaReadJob job, AreaSceneDiag d)
    {
        int near = r + AIBaseAreaMap.SceneNear;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CustomSceneCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                d.scenes++;
                if (!em.HasComponent<LocalTransform>(e)) continue;
                d.scenesWithTransform++;
                int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (math.abs(t.x - b.x) > near || math.abs(t.y - b.y) > near) continue;
                d.scenesNear++;
                job.Scenes.Add(new AreaScene { name = em.GetComponentData<CustomSceneCD>(e).name.ToString(), x = t.x, y = t.y });
            }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CustomSceneObjectCD>()))
            d.sceneObjects = q.CalculateEntityCount();
    }

    // Once per mod frame (AIPlayerSpikeMod.Update, right after AITestControl.Frame; S4 C4), outside every character scope; nothing
    // without a started read.
    public static void Frame(World server, float now)
    {
        var run = _run;
        if (run == null) return;
        try
        {
            if (run.dump && !AIBody.TestCommandsOn) { Drop("testcmds.on 없음"); return; }   // S4 C4: the switch stops the test dump only
            if (server == null || !server.IsCreated || run.server != server || AIPlayerSpikeMod.WorldId != run.job.World) { Drop("월드가 바뀜"); return; }
            if (run.write != null) { if (run.write.IsCompleted) Written(server, run); return; }
            if (!run.job.TilesDone) { Tiles(server, run); return; }
            Finished(run);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("basearea: read failed", e);
            Drop("오류: " + e.Message);
        }
    }

    private static void Drop(string why)
    {
        var run = _run; _run = null;
        if (run == null) return;
        Log($"stopped r={run.job.R} at row {run.job.NextRow}/{run.job.N}: {why}");
        if (!run.dump) { Done(run, null); return; }   // C4 검수 M1: the judgement's read tells its stop
        if (run.dump) AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 읽기 멈춤(r={run.job.R}): {why}");
    }

    // C4 검수 M1: done called in a try — a throw in it is told once more as a stop (null), so the judgement never stays reading
    private static void Done(Run run, AreaInput a)
    {
        var d = run.done; run.done = null;
        if (d == null) return;
        try { d(a, run.job); }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("basearea: the read's done failed", e);
            if (a != null) { try { d(null, run.job); } catch (Exception e2) { AIPlayerSpikeMod.LogError("basearea: the read's stop failed", e2); } }
        }
    }

    // one frame of rows (AreaReadJob.Step: the time budget, at least one row)
    private static void Tiles(World server, Run run)
    {
        double t0 = Ms();   // 검수 낮음 3: the reader (its registry sync) is this frame's cost too
        var tr = new AITileReader(server);
        double setup = Ms() - t0;
        if (!tr.Ok) { Drop("칸 자료(SubMapRegistry)를 읽지 못함"); return; }
        var job = run.job;
        int first = job.NextRow;
        int rows = job.Step(Ms, y => ReadRow(tr, job, y, run.layers));
        job.AddToLastFrame(setup);
        double ms = job.FrameLog[job.FrameLog.Count - 1].ms;
        AIFrameProf.Add("basearea.read", ms);
        Log($"read r={job.R} frame {job.Frames}: rows {first}..{first + rows - 1} of {job.N} (y {job.RowY(first)}..{job.RowY(first + rows - 1)}, {rows * job.N} cells) {F2(ms)} ms; unloaded so far {job.Unloaded}");
    }

    // the Core table of tile type values (AIBaseAreaScan.Tile*) against the game's enum: a read is refused when they differ
    private static bool TileTypesMatch(out string bad)
    {
        var l = new List<string>();
        void C(string n, TileType t, int v) { if ((int)t != v) l.Add($"{n} {(int)t}≠{v}"); }
        C("pit", TileType.pit, AIBaseAreaScan.TilePit); C("wall", TileType.wall, AIBaseAreaScan.TileWall); C("thinWall", TileType.thinWall, AIBaseAreaScan.TileThinWall);
        C("circuitPlate", TileType.circuitPlate, AIBaseAreaScan.TileCircuitPlate); C("floor", TileType.floor, AIBaseAreaScan.TileFloor); C("bridge", TileType.bridge, AIBaseAreaScan.TileBridge);
        C("fence", TileType.fence, AIBaseAreaScan.TileFence); C("rug", TileType.rug, AIBaseAreaScan.TileRug); C("rail", TileType.rail, AIBaseAreaScan.TileRail);
        C("greatWall", TileType.greatWall, AIBaseAreaScan.TileGreatWall); C("litFloor", TileType.litFloor, AIBaseAreaScan.TileLitFloor); C("looseFlooring", TileType.looseFlooring, AIBaseAreaScan.TileLooseFlooring);
        C("immune", TileType.immune, AIBaseAreaScan.TileImmune); C("bigRoot", TileType.bigRoot, AIBaseAreaScan.TileBigRoot); C("ancientCrystal", TileType.ancientCrystal, AIBaseAreaScan.TileAncientCrystal);
        bad = string.Join(", ", l);
        return l.Count == 0;
    }

    private static string SetName(int tileset)
    {
        if (_setNames == null)
        {
            var names = new string[(int)Tileset.MAX_VALUE + 1];
            for (int i = 0; i < names.Length; i++) names[i] = ((Tileset)i).ToString();
            _setNames = names;
        }
        return tileset >= 0 && tileset < _setNames.Length ? _setNames[tileset] : tileset.ToString(CultureInfo.InvariantCulture);
    }

    // one row of the window: each tile's facts from one pass over its layers (AITileReader.Read with the layer list) and the
    // sub map lookup (AITileReader.Loaded); the codes are AIBaseAreaScan.Code
    private static void ReadRow(AITileReader tr, AreaReadJob job, int y, List<TileCD> layers)
    {
        for (int x = job.LoX; x < job.LoX + job.N; x++) job.Put(x, y, CellAt(tr, x, y, layers));
    }

    // one tile's facts (a window row's, and S4 C5b's live code of a dug tile and its neighbours)
    private static AreaCell CellAt(AITileReader tr, int x, int y, List<TileCD> layers)
    {
        var p = new int2(x, y);
        var cell = new AreaCell();
        cell.loaded = tr.Loaded(p, out cell.bare);
        if (cell.loaded)
        {
            layers.Clear();
            tr.Read(p, out AITileReader.Cell c, layers);
            cell.wall = c.HasWall;
            if (c.HasWall) cell.wallTileset = SetName(c.Wall.tileset);
            for (int i = 0; i < layers.Count; i++) AIBaseAreaScan.Layer(ref cell, (int)layers[i].tileType);   // fence, great wall, floor, solid
            bool waterTop = c.Top.tileType == TileType.water;
            cell.lava = waterTop && c.Top.tileset == (int)Tileset.Lava;   // AIPlaceSpot.IsLava
            cell.water = waterTop && !cell.lava;                          // AIFarm.IsWater
            cell.pit = c.Top.tileType == TileType.pit;
            cell.immune = c.HasImmune;
            cell.spawnPad = AIPlaceGrid.SpawnPad(x, y);
        }
        return cell;
    }

    /// <summary>
    /// S4 C5b (설계 6.6): one tile's area-input code read live, by the same facts as a window row (no objects laid: a door is not
    /// seen — AIBaseAreaRules.AddLive keeps the range's doors). The game thread; AIBaseArea.PinTiles reads the dug tiles with it.
    /// </summary>
    public static char LiveCode(AITileReader tr, int x, int y) => AIBaseAreaScan.Code(CellAt(tr, x, y, _liveLayers));
    private static readonly List<TileCD> _liveLayers = new List<TileCD>();

    // S4 C4: the area-input finished on the game thread (basearea.finish); a judgement's read hands it to done, the dump builds it
    // on a worker thread (Written reports it)
    private static void Finished(Run run)
    {
        var job = run.job;
        double t0 = Ms();
        var core = AIBaseAreaScan.CoreAnchor(job.Objects);
        var a = job.Finish(run.at && !string.IsNullOrEmpty(run.atId) ? run.atId : AIWorldBaseSet.MainId,
            core.HasValue, core?.x ?? 0, core?.y ?? 0,
            run.hasHost, run.host.x, run.host.y, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // 가상 벽 검수 중요 1 (HEAD 결정): the '#' tiles of the placed-wall ledger (a member's wall) — a gap's end that is a person's.
        // No ledger (not read, broken): none; the gaps then take only made ends (B · f · D)
        try
        {
            var ledger = AIPlacedWallBook.Ledger(a.world);
            if (ledger != null) foreach (var w in ledger.All()) if (a.At(w.X, w.Y) == '#') a.placedWalls.Add((w.X, w.Y));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: placed-wall ledger read failed (no placed walls given)", e); }
        // the objects an AI member placed (the placed-object ledger: origin ai, the same item at the anchor) — the zone lines say 'AI가 놓은
        // 시설 n개'. No ledger: none
        try
        {
            var book = AIPlacedObjectBook.Ledger(a.world);
            if (book != null)
                foreach (var o in a.objects)
                {
                    if (o.scene || o.tiles.Count == 0 || o.kind != "station" && o.kind != "chest" && o.kind != "pot") continue;
                    var at = AIBaseAreaMap.AnchorOf(o); var row = book.At(at.x, at.y);
                    if (row != null && row.Origin == AIPlacedObjects.Ai && row.Item == o.id) a.aiPlaced.Add(at);
                }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: placed-object ledger read failed (no AI stations told)", e); }
        run.info.finishMs = Ms() - t0;
        AIFrameProf.Add("basearea.finish", run.info.finishMs);
        if (!run.dump)
        {
            _run = null;
            int objs = a.objects.Count, masked = 0;
            if (run.mask)
            {
                // 검수 중요 1: the circles taken when the objects were read (Read), the Start ring (MaskUnloaded's default).
                // 검수 사소 7: no circles or a failed mask → no judgement on an unmasked map: the read stops (MapRead(job, null) waits again)
                bool ok = run.circles != null && run.circles.Count > 0;
                if (ok)
                {
                    try { masked = AIBaseAreaScan.MaskUnloaded(a, run.circles); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: mask failed", e); ok = false; }
                }
                if (!ok)
                {
                    Log($"read r={job.R} dropped: no load circles from the read's start to mask with — not judged on an unmasked map");
                    Done(run, null);
                    return;
                }
            }
            Log($"read r={job.R} done: objects {a.objects.Count}{(masked > 0 ? $" (of {objs}; {masked} tile(s) past the Start circles masked '?')" : "")}, rails {a.rails.Count}, unloaded {a.unloaded}/{a.n * a.n}; tiles {job.Frames} frames {F2(job.TileMs)} ms (max {F2(job.MaxFrameMs)} ms a frame), finish {F2(run.info.finishMs)} ms");
            Done(run, a);
            return;
        }
        string dir = Path.Combine(Application.persistentDataPath, "AIPlayers", job.World);
        string name = $"basearea-dump-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-r{job.R.ToString(CultureInfo.InvariantCulture)}";
        run.write = System.Threading.Tasks.Task.Run(() => Build(run, a, dir, name));
    }

    // the input's map, the verdict, the prompt and the dump text, then the two files — all on a worker thread (Core only; the
    // input does not change after Finish); the built line is logged on the game thread (Written)
    private static string Build(Run run, AreaInput a, string dir, string name)
    {
        var job = run.job; var info = run.info;
        double t0 = Ms();
        var m = AIBaseAreaMap.Build(a, AIBaseAreaMap.MapVer);   // 가상 벽 + 가둠 벽: the judge's map (needs_wider on the same zones)
        info.canJudge = AIBaseAreaMap.CanJudge(a, out info.canJudgeWhy);
        info.needsWider = AIBaseAreaMap.NeedsWider(m, out info.needsWiderWhy);
        info.autoWider = run.autoWider && info.needsWider && job.R < AIBaseAreaMap.WideRadius;
        info.wideRadius = AIBaseAreaMap.WideRadius;
        info.zones = m.Zones.Count; info.unnamed = m.Unnamed; info.named = m.Zones.Count - m.Unnamed;
        info.file = name + ".json";
        string prompt = AIBaseAreaMap.Prompt(m);
        info.buildMs = Ms() - t0;
        string json = AIBaseAreaScan.Dump(a, info);
        run.summary = AIBaseAreaScan.Summary(a, info);
        run.built = $"built r={job.R}: zones {info.zones} (named {info.named}), can_judge={info.canJudge}{(info.canJudge ? "" : $" ({info.canJudgeWhy})")}, needs_wider={info.needsWider}{(info.needsWider ? $" ({info.needsWiderWhy})" : "")}, unloaded {a.unloaded}/{a.n * a.n}, bare {job.Bare}, objects {a.objects.Count}, rails {a.rails.Count}, scenes {a.scenes.Count}; finish {F2(info.finishMs)} ms on the game thread, build {F2(info.buildMs)} ms on a worker thread; tiles {job.Frames} frames {F2(job.TileMs)} ms (max {F2(job.MaxFrameMs)} ms a frame); wrote {Path.Combine(dir, name)}.json|.txt";
        var utf8 = new UTF8Encoding(false);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name + ".json");
        File.WriteAllText(path, json, utf8);
        File.WriteAllText(Path.Combine(dir, name + ".txt"), prompt, utf8);
        return path;
    }

    private static void Written(World server, Run run)
    {
        _run = null;
        if (run.write.IsFaulted || run.write.IsCanceled)
        {
            AIPlayerSpikeMod.LogError("basearea: dump write failed", run.write.Exception);
            AIPlayerSpikeMod.Reply($"[시험용] 기지 범위 덤프 쓰기 실패(r={run.job.R}): {run.write.Exception?.GetBaseException().Message}");
            return;
        }
        if (run.built != null) Log(run.built);
        Log("dump " + run.summary + " → " + run.write.Result);
        AIPlayerSpikeMod.Reply("[시험용] " + run.summary);
        if (!run.info.autoWider) return;
        using (AIAgent.Enter(run.agent))
        {
            if (run.player == Entity.Null || !server.EntityManager.Exists(run.player)) { Log($"wider r={AIBaseAreaMap.WideRadius} not read: the member is gone"); return; }
            if (!Start(server, run.player, AIBaseAreaMap.WideRadius, false, out string why, dump: true)) AIPlayerSpikeMod.Reply($"[시험용] r={AIBaseAreaMap.WideRadius} 다시 읽기 못 함: {why}");
        }
    }
}
