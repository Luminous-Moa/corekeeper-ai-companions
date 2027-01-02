using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// Observed walkability and area/exit travel decisions (2026-11-08 area-exit-design.md). Only cells this character has
// seen are used: the area split, the exits and every question come from the observed map; nothing off screen is read.
public static class AITravel
{
    private sealed class State
    {
        public string World, Path;
        public float NextObserve, NextSave;
        public bool HasObsTile;
        public int2 LastObsTile;
        public int ObsStripe;
        public bool Dirty;
        public bool ExitDirty;
        public long ExitPendingSeq;
        public int ExitSeq;
        public Dictionary<AITravelRules.Cell, bool> Map = new Dictionary<AITravelRules.Cell, bool>();
        // Runtime observation sequence per newly seen cell; cells loaded via Fill are omitted and treated as seq 0.
        public readonly Dictionary<AITravelRules.Cell, int> FirstSeenSeq = new Dictionary<AITravelRules.Cell, int>();
        public int SeenSeq;
        public int ResetGen = 1;
        public readonly HashSet<AITravelRules.Cell> Visited = new HashSet<AITravelRules.Cell>();
        public readonly Queue<AITravelRules.Cell> VisitedOrder = new Queue<AITravelRules.Cell>();
        public bool HasLastVisitedTile;
        public int2 LastVisitedTile;
        // Observed tiles with unbridged water over walkable ground; saved in why as '~' while Map keeps true.
        public HashSet<AITravelRules.Cell> OverGround = new HashSet<AITravelRules.Cell>();
        // Runtime-only observed static damage-floor tiles (not persisted to travel-memory.json).
        public readonly HashSet<AITravelRules.Cell> DamageFloor = new HashSet<AITravelRules.Cell>();
        // Remembered block reason (AIMapWhy codes) for blocked tiles in Map; saved as "why".
        public Dictionary<AITravelRules.Cell, byte> Why = new Dictionary<AITravelRules.Cell, byte>();
        // Remembered tileset (0..90) for Wall and Root tiles in Map; saved as "mat".
        public Dictionary<AITravelRules.Cell, byte> Tileset = new Dictionary<AITravelRules.Cell, byte>();
        public ObservedGrid Grid = new ObservedGrid();   // the same cells in blocks, for the area analysis window
        public Dictionary<string, ExitRecord> Exits = new Dictionary<string, ExitRecord>(StringComparer.Ordinal);
        public AreaTracker Areas = new AreaTracker();
        // the last area analysis (recomputed when the map changed and at most every AnalyzeSeconds)
        public AIAreaRules.Map Analysis; public Dictionary<int, int> Ids = new Dictionary<int, int>();
        public AITravelRules.Cell AnalysisCentre; public float NextAnalyze, NextOutside; public bool AnalysisDirty = true;
        public readonly AITravelRules.AnalysisTimes AnalysisTimes = new AITravelRules.AnalysisTimes();   // 분석 시간 요약 (one line every 30 s)
        // 탐험 지도 판정: MapRev counts the changes of Map; a look (AIExploreJudge) is kept while the map and the cell it
        // was made from are the same. Two are kept: a choice build reads from the cell of its observation and the running
        // travel from the cell it last ticked on (a cell apart at times).
        public int WalkOpenRev, WalkChangedRev;
        public int MapRev, JudgeNext, JudgeBoatMode; public readonly JudgeSlot[] Judges = { new JudgeSlot(), new JudgeSlot() };
        // 모드성능 S3: the cells this map changed since the home distance map (AIHomePath) last took them; HomeGen counts the whole-map
        // changes (another world, a load) after which it is built again; HomeOverflow: more changes than kept (built again too)
        public readonly List<AITravelRules.Cell> HomeChanges = new List<AITravelRules.Cell>(); public int HomeGen; public bool HomeOverflow;
    }
    private sealed class JudgeSlot { public int BoatMode; public AIExploreJudge.Look Look; public int Rev = -1; public int EdgeVer = -1; public int NoNewGen = -1; public AITravelRules.Cell At; }
    public const float AnalyzeSeconds = 0.5f;
    internal const float SaveIntervalSecs = 60f;
    // What this character actually found after taking an exit, kept across runs and sessions (keyed by the exit's gate
    // cell and the direction it was taken in). Each exit keeps its observed history.
    private sealed class ExitRecord { public int Visits, Steps, Seq; public string Outcome = ""; public ExitOutcome Kind; }
    // 'S' marks sea water, 'W' ordinary water and '~' water over walkable ground.
    [Serializable] public class MemoryData
    {
        public int version = 7; public int[] xy = new int[0]; public bool[] walk = new bool[0];
        public string why = "";
        public string mat = "";
        public string[] exitKeys = new string[0]; public int[] exitVisits = new int[0]; public int[] exitSteps = new int[0]; public int[] exitSeq = new int[0]; public string[] exitOutcomes = new string[0];
        public int[] exitKinds = new int[0];   // the outcome as a value (ExitOutcome); none / another length (an older file): ExitOutcomes.FromWords of the words
        public int[] areaIds = new int[0]; public int[] areaAnchors = new int[0]; public int[] areaVisits = new int[0]; public int[] areaSeq = new int[0];
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.Travel);
    internal static int WalkOpenRev => S.WalkOpenRev;
    internal static int WalkChangedRev => S.WalkChangedRev;
    internal static int MapRev => S.MapRev;   // the member's map changes so far (the failure memory's recheck reads it)
    internal static AITravelRules.Cell Cell(int2 p) => new AITravelRules.Cell(p.x, p.y);
    internal static int2 Tile(AITravelRules.Cell p) => new int2(p.X, p.Y);
    private const int VisitedMax = 8192;

    // Records a tile this character stood on in runtime memory (FIFO-capped, not persisted to disk).
    internal static void NoteVisited(int2 tile)
    {
        if (AIAgent.Cur == null) return;
        var s = Ensure();
        if (s.HasLastVisitedTile && s.LastVisitedTile.Equals(tile)) return;
        s.HasLastVisitedTile = true;
        s.LastVisitedTile = tile;
        var cell = Cell(tile);
        if (s.Visited.Add(cell))
        {
            s.VisitedOrder.Enqueue(cell);
            while (s.Visited.Count > VisitedMax && s.VisitedOrder.Count > 0)
                s.Visited.Remove(s.VisitedOrder.Dequeue());
        }
    }

    // Returns true if this character has stood on (x, y) during the current world session.
    internal static bool HasVisited(int x, int y)
    {
        if (AIAgent.Cur == null) return false;
        var s = Ensure();
        return s.Visited.Contains(new AITravelRules.Cell(x, y));
    }
    private static void RequestTravelHooksFull()
    {
        var agent = AIAgent.Cur;
        if (agent == null) return;
        AIWState.RequestFull(agent, "AITravel.State.Map");
        AIWState.RequestFull(agent, "AITravel.State.Why");
        AIWState.RequestFull(agent, "AITravel.State.Tileset");
        AIWState.RequestFull(agent, "AITravel.State.OverGround");
    }

    private static State Ensure()
    {
        var s = S; string world = AIPlayerSpikeMod.WorldId ?? "";
        if (s.World == world) return s;
        Save(s); // retain the last observation before switching worlds, even inside the periodic-save window
        s.World = world; s.Map.Clear(); s.OverGround.Clear(); s.Why.Clear(); s.Tileset.Clear(); s.DamageFloor.Clear(); s.FirstSeenSeq.Clear(); s.SeenSeq = 0; s.ResetGen++; s.Visited.Clear(); s.VisitedOrder.Clear(); s.HasLastVisitedTile = false; s.LastVisitedTile = default; s.Grid.Clear(); s.Exits.Clear(); s.ExitSeq = 0; s.NextObserve = 0; s.NextSave = Time.realtimeSinceStartup + SaveIntervalSecs; s.HasObsTile = false; s.Dirty = false; s.ExitDirty = false; s.ExitPendingSeq = 0;
        RequestTravelHooksFull();
        s.WalkOpenRev++; s.WalkChangedRev++;
        s.Areas.Reset(); s.Analysis = null; s.Ids.Clear(); s.AnalysisDirty = true; s.NextAnalyze = s.NextOutside = 0; s.MapRev++; s.HomeGen++; s.HomeChanges.Clear(); s.HomeOverflow = false; foreach (var j in s.Judges) j.Look = null;
        s.Path = string.IsNullOrEmpty(world) ? null : System.IO.Path.Combine(AIMemory.CharDir(world), FileName);
        _ahead.TryGetValue(AIAgent.Cur.Id, out var ahead); _ahead.Remove(AIAgent.Cur.Id);   // travelload: used once (or not at all)
        if (s.Path != null) using (AIFrameProf.S("travel.load")) Load(s, ahead);
        return s;
    }

    // ---- travelload (2026-11-16, work/2026-11/2026-11-15-플레이끊김/prep368.md A1, travelload-impl.md): the first read of
    // the world's travel-memory.json off the main thread. The base14g frame 23:04:47.616 (prep 368.5 ms at cands:breakables,
    // CPU 19.5 ms) was this member's first Ensure reading the file (285 KB) on the main thread inside a decision preparation.
    // The join (AIPlayerSpikeMod.Step1_CreateThinWorld) starts the read and its JsonUtility parse on a pool thread
    // (AIReadAhead); the first Ensure takes it (the same file content: no post for the file since, AIReadAhead.TryTake; the
    // same parse; the same fill, Fill) and touches no file then, or waits for it while it runs until it ends (as the old
    // read waited; TakeWaitMs -1 — hitchport 검수 L1, as FightsOf's 검수 1: a timeout followed by a second whole read on the
    // main thread was worse than the old read alone, and the read ahead is that same read). Anything else (no read ahead,
    // another world, a post since, the writer's wait ran out, only a .old, a read error) reads the old way on the main
    // thread. Timed as travel.load (the main thread's part) and travel.load.wait (its wait for the read ahead); one
    // "TRAVEL loaded" line per member and world.
    public const string FileName = "travel-memory.json";
    public const int TakeWaitMs = -1;   // until the read ahead ends (the old read had no limit of its own); no main-thread read after a wait
    private static readonly Dictionary<string, AIReadAhead<State>> _ahead = new Dictionary<string, AIReadAhead<State>>(StringComparer.Ordinal);   // member id -> its read ahead (main thread)
    private static MemoryData Parse(string text) => JsonUtility.FromJson<MemoryData>(text);   // [ThreadSafe] (JSONSerializeModule FromJsonInternal)
    // pool thread: the file's cells, exits and areas in a State of its own; TakeFilled moves them into the member's
    private static State ParseFilled(string text) { var f = new State(); Fill(f, Parse(text)); return f; }
    private static void TakeFilled(State s, State f)
    {
        s.Map = f.Map; s.OverGround = f.OverGround; s.Why = f.Why; s.Tileset = f.Tileset; s.Grid = f.Grid; s.MapRev += f.MapRev;
        s.Exits = f.Exits; s.ExitSeq = f.ExitSeq; s.Areas = f.Areas;
    }

    // the join: this member's travel memory of the world it joins, read ahead unless it is the one already held
    internal static void ReadAhead()
    {
        string id = AIAgent.Cur.Id; _ahead.Remove(id);
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (string.IsNullOrEmpty(world) || (AIAgent.Cur.Slots[AISlot.Travel] as State)?.World == world) return;   // held: Ensure reads nothing
        try { _ahead[id] = AIReadAhead<State>.Start(AIRecords.Writer, world, System.IO.Path.Combine(AIMemory.CharDir(world), FileName), ParseFilled); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("travel: the read ahead could not be started (the first use reads the file)", e); }
    }
    // the join waits for it before the member acts (AIPlayerSpikeMod.JoinReadsReady)
    internal static bool ReadAheadSettled(out string why)
    {
        why = null; string id = AIAgent.Cur.Id;
        if (!_ahead.TryGetValue(id, out var a)) return true;
        bool ok = AIReadAhead<State>.Settle(ref a, AIRecords.Writer, out why);
        _ahead[id] = a;
        return ok;
    }
    // the member left the world (AIPlayerSpikeMod.DisposeThinWorld): a read ahead not taken is dropped (its work ends unused)
    internal static void DropReadAhead() => _ahead.Remove(AIAgent.Cur.Id);

    private static double Ms(long t0) => (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    private static void Load(State s, AIReadAhead<State> ahead)
    {
        string why = ahead == null ? "no read ahead" : ahead.Key != s.World || !string.Equals(ahead.Path, s.Path, StringComparison.Ordinal) ? "the read ahead was of another world" : null;
        double waited = 0, writerMs, readMs = 0, parseMs = 0, applyMs = 0; long bytes = 0; bool present, aheadUsed = false;
        if (why == null && ahead.TryTake(AIRecords.Writer, TakeWaitMs, out waited, out why))
        {
            aheadUsed = true; present = ahead.Present; bytes = ahead.Bytes; writerMs = ahead.WriterMs; readMs = ahead.ReadMs; parseMs = ahead.ParseMs;
            if (present)
            {
                if (ahead.Error != null) AIPlayerSpikeMod.LogError("travel: remembered geometry could not be read", ahead.Error);
                else
                { long t2 = System.Diagnostics.Stopwatch.GetTimestamp(); TakeFilled(s, ahead.Value); applyMs = Ms(t2); }
            }
        }
        else if (ahead != null && ahead.GaveUp)
        {
            present = true; writerMs = ahead.WriterMs; readMs = ahead.ReadMs;
            AIPlayerSpikeMod.LogError("travel: remembered geometry could not be read", ahead.Error);
        }
        else
        {
            // the old way (dde56ad2 AITravel.Ensure), timed
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            AIRecords.WaitPath(s.Path, "travel-memory.json load");   // 기록쓰기분리 condition 3
            writerMs = Ms(t0);
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            present = File.Exists(s.Path);
            if (present)
                try
                {
                    string text = File.ReadAllText(s.Path, Encoding.UTF8);
                    readMs = Ms(t1); bytes = Encoding.UTF8.GetByteCount(text);   // the text's bytes (a byte order mark not counted)
                    long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                    var d = JsonUtility.FromJson<MemoryData>(text);
                    parseMs = Ms(t2);
                    long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Fill(s, d);
                    applyMs = Ms(t3);
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("travel: remembered geometry could not be read", e); }
            else readMs = Ms(t1);
        }
        RequestTravelHooksFull();   // the whole-map records follow the containers only when asked to
        if (waited > 0) AIFrameProf.Add("travel.load.wait", waited);
        if (waited > AIRecords.SlowNoteMs) AIFrameProf.Note($"slow io travel.load waited {waited:F0}ms for the read ahead");
        string how = aheadUsed ? (waited > 0 ? $"read ahead, the main thread waited {waited:F1} ms for it" : "read ahead, done before the first use")
            : $"read on the main thread ({why}{(waited > 0 ? $", after waiting {waited:F1} ms" : "")})";
        AIPlayerSpikeMod.Log($"TRAVEL loaded for world {s.World}: cells {s.Map.Count}, exits {s.Exits.Count}, areas {s.Areas.Areas.Count}, {(present ? $"bytes {bytes}" : "no file")}; {how}; " +
            $"wait {writerMs:F1} / read {readMs:F1} / {(aheadUsed ? "parse and fill" : "parse")} {parseMs:F1} ms {(aheadUsed ? "(background)" : "(main thread)")}, apply {applyMs:F1} ms (main thread) ({s.Path})");
    }

    // the old Ensure's fill of a parsed file (dde56ad2 AITravel.cs:64-87), the one fill of both ways. Any thread: s alone is changed.
    private static void Fill(State s, MemoryData d)
    {
        if (d != null && d.xy != null && d.walk != null)
            for (int i = 0; i < d.walk.Length && i * 2 + 1 < d.xy.Length; i++)
            {
                var c = new AITravelRules.Cell(d.xy[i * 2], d.xy[i * 2 + 1]);
                bool walk = d.walk[i];
                byte why = AIMapWhy.WhyAt(d.why, d.walk, i);
                bool og = AIMapWhy.IsWaterOverGroundAt(d.why, d.walk, i);
                if (!walk && why == AIMapWhy.Critter) { walk = true; why = AIMapWhy.Unknown; }
                s.Map[c] = walk; s.Grid.Set(c, walk && !og); s.MapRev++;
                if (og) s.OverGround.Add(c); else s.OverGround.Remove(c);
                AIMapWhy.Note(s.Why, c, walk, why);
                AIMapWhy.NoteTileset(s.Tileset, c, walk, why, AIMapWhy.TilesetAt(d.mat, d.walk, why, i));
            }
        bool kinds = d?.exitKeys != null && d.exitKinds != null && d.exitKinds.Length == d.exitKeys.Length;
        if (d?.exitKeys != null)
            for (int i = 0; i < d.exitKeys.Length; i++)
            {
                var r = new ExitRecord
                {
                    Visits = d.exitVisits != null && i < d.exitVisits.Length ? d.exitVisits[i] : 0,
                    Steps = d.exitSteps != null && i < d.exitSteps.Length ? d.exitSteps[i] : 0,
                    Seq = d.exitSeq != null && i < d.exitSeq.Length ? d.exitSeq[i] : 0,
                    Outcome = d.exitOutcomes != null && i < d.exitOutcomes.Length ? d.exitOutcomes[i] ?? "" : ""
                };
                r.Kind = kinds ? (ExitOutcome)d.exitKinds[i] : ExitOutcomes.FromWords(r.Outcome);
                string key = MigrateExitKey(d.exitKeys[i]);
                if (key != null && (!s.Exits.TryGetValue(key, out var old) || old.Seq < r.Seq)) { s.Exits[key] = r; s.ExitSeq = Math.Max(s.ExitSeq, r.Seq); }
            }
        if (d?.areaIds != null)
            for (int i = 0; i < d.areaIds.Length; i++)
            {
                if (d.areaAnchors == null || i * 2 + 1 >= d.areaAnchors.Length) break;
                var k = new AreaTracker.Known { Id = d.areaIds[i], Anchor = new AITravelRules.Cell(d.areaAnchors[i * 2], d.areaAnchors[i * 2 + 1]),
                    Visits = d.areaVisits != null && i < d.areaVisits.Length ? d.areaVisits[i] : 0, Seq = d.areaSeq != null && i < d.areaSeq.Length ? d.areaSeq[i] : 0 };
                s.Areas.Areas[k.Id] = k; s.Areas.NextId = Math.Max(s.Areas.NextId, k.Id + 1); s.Areas.Seq = Math.Max(s.Areas.Seq, k.Seq);
            }
    }
    // v2 keys were "from>exit" cells: the exit cell becomes the gate, the step from->exit its direction. v4 keys are
    // kept; v3 keys ("g:x,y", no direction) cannot tell the way out from the way back and are dropped.
    private static string MigrateExitKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key.StartsWith("g:", StringComparison.Ordinal)) return key.IndexOf(':', 2) > 0 ? key : null;
        int at = key.IndexOf('>');
        if (at < 0 || !TryCell(key.Substring(0, at), out var from) || !TryCell(key.Substring(at + 1), out var exit)) return null;
        return ExitKey(exit, AITravelRules.DirIndex(from, exit));
    }
    private static bool TryCell(string s, out AITravelRules.Cell c)
    {
        c = default; int comma = s.IndexOf(',');
        if (comma < 0 || !int.TryParse(s.Substring(0, comma), out int x) || !int.TryParse(s.Substring(comma + 1), out int y)) return false;
        c = new AITravelRules.Cell(x, y); return true;
    }
    // True when a tile has walkable ground covered by unbridged water.
    internal static bool OverGroundAt(AITileReader tr, int2 p) { tr.Read(p, out var c); return c.Walkable && c.HasWater && !c.HasBridge; }
    private static int _lastObserveFrame = -1;
    internal static void ObserveView(World server, Entity player, bool force = false)
    {
        if (string.IsNullOrEmpty(AIPlayerSpikeMod.WorldId)) return;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return;
        if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0) return;
        var s = Ensure(); float now = Time.realtimeSinceStartup;
        if (!force && now < s.NextObserve) return;
        int frame = Time.frameCount;
        if (!force && _lastObserveFrame == frame) return;
        s.NextObserve = now + 0.5f;
        if (!force) _lastObserveFrame = frame;
        using (AIFrameProf.S(force ? "travel.view.force" : "travel.view"))
        {
            var pos = AIBody.Pos(server, player); var at = AIBody.TileOf(pos); var half = AIVision.HalfExtents();
            AIWayLayer.Memory.BodyAt(at.x, at.y);   // a zero-step start lets go once the AI is on another cell (the failure memory)
            var tr = new AITileReader(server); var objects = AIObjects.BlockedStaticInView(server, player);
            var view = AIVision.ViewRect(pos, half);
            bool memSql = AIMemSql.On;
            bool full = force || !s.HasObsTile || !math.all(s.LastObsTile == at);
            int stepX = 1, startX = view.X0;
            if (full) { s.HasObsTile = true; s.LastObsTile = at; s.ObsStripe = 0; }
            else { stepX = 4; startX = view.X0 + s.ObsStripe; s.ObsStripe = (s.ObsStripe + 1) & 3; }
            for (int x = startX; x <= view.X1; x += stepX)
                for (int y = view.Y0; y <= view.Y1; y++)
                {
                    var p = new int2(x, y);
                    tr.Read(p, out var cell);
                    // Owned doors and critter-only tiles are recorded as walkable ground; in-view critter collision uses BlockedInView.
                    bool blockedObj = objects.Contains(p) && !AIEdge.IsWalkDoorTile(p) && !AIObjects.CritterOnly(player, p);
                    bool walk = cell.Walkable && !blockedObj;
                    var key = Cell(p);
                    if (cell.HasDamageFloor) s.DamageFloor.Add(key); else s.DamageFloor.Remove(key);
                    bool og = walk && cell.HasWater && !cell.HasBridge;
                    bool ogChanged = og ? s.OverGround.Add(key) : s.OverGround.Remove(key);
                    byte why = walk ? AIMapWhy.Walk : AIMapWhy.Classify(blockedObj, cell.HasWall, cell.HasRoot, cell.Top.tileType == PugTilemap.TileType.water, cell.Top.tileset, cell.Top.tileType == PugTilemap.TileType.pit, cell.HasImmune,
                        isSeaBiome: cell.Top.tileType == PugTilemap.TileType.water && cell.Top.tileset != AIMapWhy.LavaTileset
                            && (cell.Top.tileset == AIMapWhy.SeaTileset || SeaBiome?.Invoke(server, p) == true));
                    byte ts = (why == AIMapWhy.Wall || why == AIMapWhy.ImmuneWall) ? AIMapWhy.ClampTileset(cell.Wall.tileset)
                        : why == AIMapWhy.Root ? AIMapWhy.ClampTileset(cell.Root.tileset)
                        : AIMapWhy.UnknownTileset;
                    bool hadOldWhy = s.Why.TryGetValue(key, out byte oldWhy);
                    bool whyChanged = AIMapWhy.Note(s.Why, key, walk, why);
                    if (hadOldWhy && oldWhy == AIMapWhy.ImmuneWall && (walk || why != AIMapWhy.ImmuneWall)) OnImmuneCleared?.Invoke(p);
                    bool tsChanged = AIMapWhy.NoteTileset(s.Tileset, key, walk, why, ts);
                    bool hadKey = s.Map.TryGetValue(key, out bool old);
                    bool prevWalkable = hadKey && old && !(og ^ ogChanged);
                    bool newWalkable = walk && !og;
                    if (hadKey && prevWalkable != newWalkable)
                    {
                        s.WalkChangedRev++;
                        if (newWalkable) s.WalkOpenRev++;
                    }
                    bool mapChanged = !hadKey || old != walk;
                    if (mapChanged)
                    {
                        s.Map[key] = walk;
                        if (!hadKey) s.FirstSeenSeq[key] = ++s.SeenSeq;
                    }
                    if (mapChanged) { if (AISceneLog.On) AIWState.Note("AITravel.State.Map", key, walk); }
                    if (ogChanged) { if (AISceneLog.On) AIWState.Note("AITravel.State.OverGround", key, og ? "1" : null, isSet: true); }
                    if (whyChanged) { if (AISceneLog.On) AIWState.Note("AITravel.State.Why", key, s.Why.TryGetValue(key, out byte storedWhy) ? (object)storedWhy : null); }
                    if (tsChanged) { if (AISceneLog.On) AIWState.Note("AITravel.State.Tileset", key, s.Tileset.TryGetValue(key, out byte storedTs) ? (object)storedTs : null); }
                    if (mapChanged || ogChanged) { s.Grid.Set(key, walk && !og); s.AnalysisDirty = true; if (s.HomeChanges.Count < HomeChangesMax) s.HomeChanges.Add(key); else s.HomeOverflow = true; }
                    if (mapChanged || ogChanged || whyChanged || tsChanged) { s.Dirty = true; s.MapRev++; }
                    if (memSql && !hadKey) AIMemSql.Cell(key.X, key.Y);
                }
            if (memSql) AIMemSql.FlushCells(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        if (s.Dirty && s.Path != null && now >= s.NextSave)
        {
            s.NextSave = now + SaveIntervalSecs;
            Save(s);
        }
    }
    private static void Save(State s) { if (!s.Dirty || s.Path == null) return; using (AIFrameProf.S("travel.save")) SaveImpl(s); }
    // 기억고침묶음 4 (사용자 결정 2026-11-25 "그렇게 하자"): travel-memory.json is saved where memory.json is — leaving the world
    // (AIBrain.Reset: a leave, /ai off, the game's exit through the leave) as AIMemory.Save(false), and another world (Ensure
    // above) — when dirty. The 10 s save is in ObserveView, which runs wherever the view is read — the travel, goto and dig skills,
    // the navigator, and the brain's candidate building (AIBrain.Loop cand.compose.view, the explore candidates) — at most every
    // 0.5 s, and saves only once 10 s have passed: after the last move a dirty result waited for the next such call (review-4).
    // The move's end saves it at once (SaveAtMoveEnd below). Nothing when nothing changed (Save: not dirty, or no world file yet).
    internal static void SaveNow() => SaveSafe(S, "reset");
    // 검수 반영 (review.md 중요-1·사소-9, HEAD 2026-11-25): a save outside Observe never throws into its caller (Reset's rest, the move
    // end's caller) — said once in the log. Save itself: nothing when not dirty, so a second call right after writes nothing.
    private static bool _saveErrSaid;
    private static void SaveSafe(State s, string why)
    {
        try { Save(s); }
        catch (Exception e) { if (!_saveErrSaid) { _saveErrSaid = true; AIPlayerSpikeMod.LogError($"TRAVEL: travel-memory.json not saved ({why}; said once)", e); } }
    }
    private static void SaveImpl(State s)
    {
        // the cells go into the snapshot; d keeps its cell fields empty and carries the exits and areas
        var snap = AITravelSave.Take(s.Map.Count);
        var d = new MemoryData();
        int i = 0;
        foreach (var kv in s.Map)
        {
            snap.Xy[i * 2] = kv.Key.X;
            snap.Xy[i * 2 + 1] = kv.Key.Y;
            snap.Walk[i] = kv.Value;
            bool og = kv.Value && s.OverGround.Count > 0 && s.OverGround.Contains(kv.Key);
            byte k = kv.Value || !s.Why.TryGetValue(kv.Key, out byte wk) ? AIMapWhy.Unknown : wk;
            snap.Why[i] = AIMapWhy.WriteChar(kv.Value, k, og);
            byte ts = !kv.Value && AIMapWhy.HasTileset(k) && s.Tileset.TryGetValue(kv.Key, out byte tk) ? tk : AIMapWhy.UnknownTileset;
            snap.Mat[i] = AIMapWhy.WriteTilesetChar(kv.Value, k, ts);
            i++;
        }
        int n = s.Exits.Count; d.exitKeys = n == 0 ? Array.Empty<string>() : new string[n]; d.exitVisits = n == 0 ? Array.Empty<int>() : new int[n]; d.exitSteps = n == 0 ? Array.Empty<int>() : new int[n]; d.exitSeq = n == 0 ? Array.Empty<int>() : new int[n]; d.exitOutcomes = n == 0 ? Array.Empty<string>() : new string[n]; d.exitKinds = n == 0 ? Array.Empty<int>() : new int[n];
        i = 0; foreach (var kv in s.Exits) { d.exitKeys[i] = kv.Key; d.exitVisits[i] = kv.Value.Visits; d.exitSteps[i] = kv.Value.Steps; d.exitSeq[i] = kv.Value.Seq; d.exitOutcomes[i] = kv.Value.Outcome; d.exitKinds[i++] = (int)kv.Value.Kind; }
        int a = s.Areas.Areas.Count; d.areaIds = a == 0 ? Array.Empty<int>() : new int[a]; d.areaAnchors = a == 0 ? Array.Empty<int>() : new int[a * 2]; d.areaVisits = a == 0 ? Array.Empty<int>() : new int[a]; d.areaSeq = a == 0 ? Array.Empty<int>() : new int[a];
        i = 0; foreach (var k in s.Areas.Areas.Values) { d.areaIds[i] = k.Id; d.areaAnchors[i * 2] = k.Anchor.X; d.areaAnchors[i * 2 + 1] = k.Anchor.Y; d.areaVisits[i] = k.Visits; d.areaSeq[i++] = k.Seq; }
        // The snapshot and d are filled on the main thread; the JSON is written on the writer thread, which then gives the
        // snapshot back. After an exception here the writer may still hold it, so it is not given back here.
        bool hadExitDirty = s.ExitDirty || (s.ExitPendingSeq > 0 && !AIRecords.Writer.IsDone(s.ExitPendingSeq));
        int savedGen = s.ResetGen;
        try
        {
            s.Dirty = false; s.ExitDirty = false;
            long seq = AIRecords.Writer.Replace(s.Path, WriteTravel(snap, d), Encoding.UTF8, null, MarkTravelDirty(s, savedGen, hadExitDirty), GiveBack(snap));
            s.ExitPendingSeq = hadExitDirty ? seq : 0;
        }
        catch (Exception e) { s.Dirty = true; if (hadExitDirty) s.ExitDirty = true; AIPlayerSpikeMod.LogError("travel: could not save observed geometry", e); }
    }
    private static Func<TextWriter, long> WriteTravel(AITravelSave snap, MemoryData rest) => w => AITravelSave.Write(w, snap, JsonUtility.ToJson(rest));
    private static Action GiveBack(AITravelSave snap) => () => AITravelSave.Return(snap);
    private static Action<string> MarkTravelDirty(State s, int savedGen, bool hadExitDirty) => p => { if (s.Path == p && s.ResetGen == savedGen) { s.Dirty = true; if (hadExitDirty) s.ExitDirty = true; } };
    internal static bool KnownWater(int2 p) => TryGetObservedTile(p, out var v) && !v.WaterOverGround && AIMapWhy.IsWater(v.Why);
    internal static bool KnownSeaWater(int2 p) => TryGetObservedTile(p, out var v) && !v.WaterOverGround && AIMapWhy.IsSeaWater(v.Why);
    private static bool WaterPassable(AITravelRules.Cell c) => KnownWater(Tile(c));
    internal static bool KnownWalkable(int2 p) { var s = Ensure(); return s.Map.TryGetValue(Cell(p), out bool w) && w && !(s.OverGround.Count > 0 && s.OverGround.Contains(Cell(p))); }   // (crossfill2 재검수 S-c: water over ground, read time)
    internal static bool KnownDamageFloor(int2 p) { var s = Ensure(); return s.DamageFloor.Count > 0 && s.DamageFloor.Contains(Cell(p)); }
    internal static bool KnownDamageFloor(AITravelRules.Cell c) { var s = Ensure(); return s.DamageFloor.Count > 0 && s.DamageFloor.Contains(c); }
    // 2026-11-09 실기 D4: this character's own per-tile observation of a tile, the one answer to "may it walk there out of
    // view". AIFastWalkRunner and AIWalkStep walk on it (KnownWalkable), and the dig planner (AITunnel PlanBatch) reads the same
    // value for every out-of-view open tile, so a route planned as open is one the walk accepts.
    internal const byte MapUnknown = 0, MapWalk = 1, MapBlocked = 2;
    internal static byte MapState(int2 p) { var s = Ensure(); return !s.Map.TryGetValue(Cell(p), out bool w) ? MapUnknown : w && !(s.OverGround.Count > 0 && s.OverGround.Contains(Cell(p))) ? MapWalk : MapBlocked; }   // (재검수 S-c)
    // Raw Map walkability without the OverGround block filter, used by failure-memory evidence for stable reload comparison.
    internal static byte MapStateSaved(int2 p) { var s = Ensure(); return !s.Map.TryGetValue(Cell(p), out bool w) ? MapUnknown : w ? MapWalk : MapBlocked; }
    internal static bool Known(int2 p) => Ensure().Map.ContainsKey(Cell(p));
    internal static int ObservedCount => Ensure().Map.Count;
    internal static int ProgressBucketCount => AITravelRules.ProgressBucket(ObservedCount);
    internal static bool TestOnlyNothingNew;
    private static int _nonewGen;
    internal static int NoNewGen => _nonewGen;
    internal static void SetTestNothingNew(bool on) { TestOnlyNothingNew = on; _nonewGen++; }
    internal static int ConnectedUnknown(int2 t)
    {
        if (TestOnlyNothingNew) return 0;
        return Ensure().Grid.CountConnectedUnknown(t.x, t.y);
    }
    internal static bool HasForwardUnknown(int2 t, int2 dir)
    {
        if (TestOnlyNothingNew) return false;
        var rect = AIViewRect.NoveltyRect(new float2(t.x, t.y), AIVision.HalfExtents());
        return Ensure().Grid.HasForwardUnknown(t.x, t.y, dir.x, dir.y, rect.X0, rect.Y0, rect.X1, rect.Y1);
    }
    internal static int DeepForwardNovelty(int2 t, int2 dir)
    {
        if (TestOnlyNothingNew) return 0;
        var rect = AIViewRect.NoveltyRect(new float2(t.x, t.y), AIVision.HalfExtents());
        return Ensure().Grid.ForwardAndTotalNovelty(t.x, t.y, dir.x, dir.y, rect.X0, rect.Y0, rect.X1, rect.Y1);
    }
    internal static Action<int2> OnImmuneCleared;
    internal static Func<World, int2, bool> SeaBiome;
    internal static Func<World, Entity, int> BoatMode;
    internal static Func<int, int, bool> OwnBoatAt;
    internal static Func<int2, AICandidate> WaterFrontier;
    internal static Func<AITileReader, int2, bool> Navigable = (tr, t) => false;
    internal static Func<World, Entity, float2, float, float2> Steer;
    internal static byte MapWhy(int2 p) { var s = Ensure(); return s.Why.Count > 0 && s.Why.TryGetValue(Cell(p), out byte k) ? k : AIMapWhy.Unknown; }
    internal static List<int2> ImmuneWallTiles()
    {
        var s = Ensure();
        var list = new List<int2>();
        foreach (var kv in s.Why) if (kv.Value == AIMapWhy.ImmuneWall) list.Add(Tile(kv.Key));
        return list;
    }
    internal readonly struct ObservedTile
    {
        public readonly byte State;
        public readonly byte Why;
        public readonly byte Tileset;
        public readonly bool WaterOverGround;
        public ObservedTile(byte state, byte why, byte tileset, bool waterOverGround)
        { State = state; Why = why; Tileset = tileset; WaterOverGround = waterOverGround; }
    }
    internal static bool TryGetObservedTile(int2 p, out ObservedTile tile)
    {
        var s = Ensure();
        var key = Cell(p);
        if (!s.Map.TryGetValue(key, out bool w)) { tile = default; return false; }
        bool og = w && s.OverGround.Count > 0 && s.OverGround.Contains(key);
        byte state = w && !og ? MapWalk : MapBlocked;
        byte why = w ? AIMapWhy.Walk : (s.Why.Count > 0 && s.Why.TryGetValue(key, out byte k) ? k : AIMapWhy.Unknown);
        byte ts = !w && AIMapWhy.HasTileset(why) && s.Tileset.Count > 0 && s.Tileset.TryGetValue(key, out byte tk) ? tk : AIMapWhy.UnknownTileset;
        tile = new ObservedTile(state, why, ts, og);
        return true;
    }
    // 모드성능 S3: the home distance map takes the cells changed since it last asked (into); false: rebuild it (another world or
    // load since gen, or more than HomeChangesMax changes)
    internal const int HomeChangesMax = 8192;
    internal static bool TakeHomeChanges(ref int gen, List<int2> into)
    {
        var s = Ensure();
        bool whole = gen != s.HomeGen || s.HomeOverflow;
        gen = s.HomeGen;
        if (!whole) foreach (var c in s.HomeChanges) into.Add(Tile(c));
        s.HomeChanges.Clear(); s.HomeOverflow = false;
        return !whole;
    }
    internal static bool HomeChangesWaiting => Ensure().HomeChanges.Count > 0 || Ensure().HomeOverflow;
    internal static void CaptureSeenMark(out int resetGen, out int seenSeq)
    {
        var s = Ensure();
        resetGen = s.ResetGen;
        seenSeq = s.SeenSeq;
    }
    internal static bool WasKnownAt(int resetGen, int seenSeq, int2 t)
    {
        var s = Ensure();
        return AITravelRules.WasKnownAt(resetGen, s.ResetGen, seenSeq, s.Map, s.FirstSeenSeq, Cell(t));
    }
    // Blocks unbridged water-over-ground tiles unless openToo explicitly admits the tile.
    private static Func<AITravelRules.Cell, bool> WrapPathAllowed(State s, Func<int2, bool> allowed, Func<AITravelRules.Cell, bool> openToo)
    {
        bool hasOverGround = s.OverGround.Count > 0;
        if (!hasOverGround && allowed == null) return null;
        return p =>
        {
            if (hasOverGround && s.OverGround.Contains(p) && (openToo == null || !openToo(p))) return false;
            return allowed == null || allowed(Tile(p));
        };
    }

    // One try of a walk's search over this member's observed map (Core/AIWalkSearch.cs).
    internal static WalkTry WalkTryOf(int2 start, int2 goal, Func<int2, bool> allowed, float tolerance, Func<int2, bool> openToo = null, (int x, int y, int r)[] avoidZones = null, Func<int2, int2, bool> edgeAllowed = null, bool boatMode = false)
    {
        var s = Ensure();
        Func<AITravelRules.Cell, bool> openTooCell = openToo == null ? (Func<AITravelRules.Cell, bool>)null : p => openToo(Tile(p));
        return new WalkTry
        {
            WaterPassable = boatMode ? (Func<AITravelRules.Cell, bool>)WaterPassable : null,
            Start = Cell(start), Goal = Cell(goal), Observed = s.Map, Allowed = WrapPathAllowed(s, allowed, openTooCell), OpenToo = openTooCell, Tolerance = tolerance, AvoidZones = avoidZones,
            EdgeAllowed = edgeAllowed == null ? (Func<AITravelRules.Cell, AITravelRules.Cell, bool>)null : (a, b) => edgeAllowed(Tile(a), Tile(b)),
        };
    }
    // the search whether a walk over observed open tiles that `allowed` lets through gets from one tile to the other
    internal static ConnectedSearch KnownConnected(int2 from, int2 to, Func<int2, bool> allowed)
    {
        var s = Ensure(); var open = WrapPathAllowed(s, allowed, null);
        return new ConnectedSearch(Cell(from), Cell(to), c => s.Map.TryGetValue(c, out bool w) && w && (open == null || open(c)));
    }
    internal static bool CanApproach(int2 at, int2 goal, float tolerance, bool boatMode = false)
        => AITravelRules.Approach(Cell(at), Cell(goal), tolerance, Ensure().Map, null, boatMode ? (Func<AITravelRules.Cell, bool>)WaterPassable : null);


    // ---- areas and exits (observed cells only)
    internal static AIAreaRules.Map Areas(AITravelRules.Cell at, bool force = false)
    {
        var s = Ensure(); float now = Time.realtimeSinceStartup;
        bool far = s.Analysis == null || Math.Abs(at.X - s.AnalysisCentre.X) + Math.Abs(at.Y - s.AnalysisCentre.Y) > 8;
        // 최종 검수 S4: a cell outside the last analysis (e.g. standing on an object cell the memory holds as blocked: the
        // analysis from there is empty) re-runs it only from a new cell and at most every OutsideSeconds; from the same
        // cell with an unchanged map it would give the same result, so only the ordinary dirty rule applies
        bool outside = !far && s.Analysis.AreaAt(at) == null && s.Analysis.ConnectorAt(at) == null && !at.Equals(s.AnalysisCentre) && now >= s.NextOutside;
        if (!far && !outside)
        {
            if (!s.AnalysisDirty) return s.Analysis;
            if (!force && now < s.NextAnalyze) return s.Analysis;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        s.Analysis = AIAreaRules.Analyze(at, s.Grid, AIAreaRules.WindowRadius);
        s.Ids = s.Areas.Assign(s.Analysis); s.AnalysisCentre = at; s.AnalysisDirty = false; s.NextAnalyze = now + AnalyzeSeconds; s.NextOutside = now + OutsideSeconds;
        LastAnalysisMs = (float)sw.Elapsed.TotalMilliseconds; AnalysisCount++;
        // 분석 시간 요약 (이동탐험 실기): one line every 30 s, never a line per analysis
        { string said = s.AnalysisTimes.Note(LastAnalysisMs, now); if (said != null) AIPlayerSpikeMod.Log(said); }
        return s.Analysis;
    }
    public const float OutsideSeconds = 0.25f;
    internal static float LastAnalysisMs;
    internal static int AnalysisCount;   // analyses run (offline tests: the rate)
    internal static int LoadedRoom(int2 tile) => AreaId(S.Analysis?.AreaAt(Cell(tile)));
    internal static int AreaId(AIAreaRules.Area area) => area != null && S.Ids.TryGetValue(area.Index, out int id) ? id : 0;
    internal static AIAreaRules.Area AreaById(AIAreaRules.Map map, int id)
    {
        if (map == null || id == 0) return null;
        foreach (var a in map.Areas) if (AreaId(a) == id) return a;
        return null;
    }
    internal static int AreaVisits(int id) => Ensure().Areas.Areas.TryGetValue(id, out var k) ? k.Visits : 0;
    internal static void NoteAreaVisit(int id) { var s = Ensure(); if (s.Areas.Areas.TryGetValue(id, out var k)) { k.Visits++; s.Dirty = true; } }

    // 최종 검수 G3: gate cell + the outward step (no area id: ids change on a split/merge, the cell and the direction do not)
    private static string ExitKey(AITravelRules.Cell gate, int dir) => "g:" + gate.X + "," + gate.Y + ":" + "EWNS"[dir & 3];
    internal static void NoteExitTaken(AITravelRules.Cell gate, int dir)
    {
        var s = Ensure(); string key = ExitKey(gate, dir);
        if (!s.Exits.TryGetValue(key, out var r)) { s.Exits[key] = r = new ExitRecord { Outcome = ExitOutcomes.CutWords, Kind = ExitOutcome.Cut }; TrimExits(s); }
        r.Visits++; r.Seq = ++s.ExitSeq; s.Dirty = true; s.ExitDirty = true;   // 검수 S5: the earlier result stays until this visit has one
        if (AIMemSql.On) AIMemSql.ExitTaken(gate.X, gate.Y, dir, key);   // 기억 SQLite B11 (on unless AIPlayers/memsql.off): the take too (the database counts visits as this record)
    }
    // 기억 SQLite B11 (the attach snapshot's part travel, AIMemSql): whether this member's travel memory is the world's (never
    // loaded here), and a copy of its exit records (reads only)
    internal static bool LoadedFor(string world) => S.World == world;
    internal static List<(string key, string outcome, int steps, int visits, int seq)> ExitsNow(out int exitSeq)
    {
        var s = S; exitSeq = s.ExitSeq;
        var l = new List<(string, string, int, int, int)>(s.Exits.Count);
        foreach (var kv in s.Exits) l.Add((kv.Key, kv.Value.Outcome, kv.Value.Steps, kv.Value.Visits, kv.Value.Seq));
        return l;
    }
    internal static List<int2> SeenCellsNow()
    {
        var s = S;
        var l = new List<int2>(s.Map.Count);
        foreach (var k in s.Map.Keys) l.Add(Tile(k));
        return l;
    }
    // the exit records' keys, kinds and words (the failure memory's seed: AIWayLayer.Memory)
    internal static List<(string key, ExitOutcome kind, string words)> ExitKinds()
    {
        var s = Ensure(); var l = new List<(string, ExitOutcome, string)>(s.Exits.Count);
        foreach (var kv in s.Exits) l.Add((kv.Key, kv.Value.Kind, kv.Value.Outcome));
        return l;
    }
    // the corridor an exit leads into from its gate and way out, in an analysis of this member's map around the gate (at most
    // maxLooks analyses; one is used again for the gates within half its window); null: not found; WayNotes.NotLooked: past the analyses
    internal static Func<int, int, int, (int x, int y)[]> CorridorFinder(int maxLooks)
    {
        var s = Ensure(); var looks = new List<(AITravelRules.Cell at, AIAreaRules.Map map)>();
        return (x, y, dir) =>
        {
            var gate = new AITravelRules.Cell(x, y);
            AIAreaRules.Map map = null;
            foreach (var l in looks) if (Math.Max(Math.Abs(l.at.X - x), Math.Abs(l.at.Y - y)) <= AIAreaRules.WindowRadius / 2) { map = l.map; break; }
            if (map == null)
            {
                if (looks.Count >= maxLooks) return WayNotes.NotLooked;   // past this round's analyses: looked at next round
                map = AIAreaRules.Analyze(gate, s.Grid, AIAreaRules.WindowRadius); looks.Add((gate, map));
            }
            var conn = map.ConnectorAt(gate);
            if (conn == null && dir >= 0 && dir < AITravelRules.Directions.Length) conn = map.ConnectorAt(AITravelRules.Add(gate, AITravelRules.Directions[dir]));
            if (conn == null) return null;
            var cs = new List<(int x, int y)>(conn.Cells.Count); foreach (var c in conn.Cells) cs.Add((c.X, c.Y));
            return cs.ToArray();
        };
    }
    internal static void NoteExitResult(AITravelRules.Cell gate, int dir, string outcome, ExitOutcome kind, int steps, bool aborted = false)
    {
        AIExperience.ExitResult(gate.X, gate.Y, dir, outcome, kind, steps, aborted);   // 기록 쪽 엮기 M2 L7: a blocked exit goes onto the open goal run (its goal_end d.blocked); never throws
        string key = ExitKey(gate, dir);   // One result for this key, including early returns below.
        if (AIMemSql.On) AIMemSql.ExitResult(gate.X, gate.Y, dir, key, outcome, kind, steps, aborted);   // 기억 SQLite B3 W8 (on unless AIPlayers/memsql.off): every result, before the early returns (the writer leaves out an aborted one of 0 steps)
        var s = Ensure();
        if (!s.Exits.TryGetValue(key, out var r)) return;
        // Leaving a just-taken exit for another action says nothing about it: an earlier real result is kept.
        if (aborted && steps == 0 && r.Kind != ExitOutcome.Cut) return;
        r.Outcome = outcome; r.Kind = kind; r.Steps = steps; r.Seq = ++s.ExitSeq; s.Dirty = true; s.ExitDirty = true;
    }
    // Saves observed travel memory at travel halt/cleanup immediately when exit records changed, otherwise respects SaveIntervalSecs.
    internal static void SaveAtMoveEnd()
    {
        var s = S; float now = Time.realtimeSinceStartup;
        if (!s.Dirty || s.Path == null) return;
        if (!s.ExitDirty && now < s.NextSave) return;
        s.NextSave = now + SaveIntervalSecs;
        SaveSafe(s, "move end");
    }
    // 이동탐험 커밋 4 (설계 4-2): the exit choices carry what the scripts read of an exit as values — the way in, the exit's own
    // record (a dead end, how many times it was gone through, no record yet: the same record the choice text says, read as values —
    // ExitValues), and the rooms it leads into (설계 2-1 ToRooms). No text and no order changes; filled
    // for every goal. list[from..]: the exit choices just made for 'area' (null: corridor ways from 'at'). entrance / current:
    // as the choice's text was made (null: neither); cameFrom: a corridor way's cell the run came from (the move rules only).
    internal static void FillExitValues(List<AICandidate> list, int from, AIAreaRules.Map map, AIAreaRules.Area area, AITravelRules.Cell at,
        Func<AIAreaRules.AreaExit, bool> entrance = null, Func<AIAreaRules.AreaExit, bool> current = null, AITravelRules.Cell? cameFrom = null)
    {
        try { FillExitValues1(list, from, map, area, at, entrance, current, cameFrom); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("travel: exit value fields failed", e); }   // the choices stay as they were made: values only
    }
    private static void FillExitValues1(List<AICandidate> list, int from, AIAreaRules.Map map, AIAreaRules.Area area, AITravelRules.Cell at,
        Func<AIAreaRules.AreaExit, bool> entrance, Func<AIAreaRules.AreaExit, bool> current, AITravelRules.Cell? cameFrom)
    {
        for (int i = from; i < list.Count; i++)
        {
            var c = list[i];
            if (c.kind != "explore" && c.kind != "travel_turn") continue;
            var gate = Cell(c.tile);
            var e = area?.Exits.Find(x => x.Gate.Equals(gate));
            if (area != null && e == null) continue;
            bool cur = e != null && current != null && current(e);
            var rec = cur ? null : e != null ? BestExit(e.Gate, e.GateOut, e) : BestExit(gate, AITravelRules.DirIndex(at, gate));
            // the choice's text says the map verdict instead of the exit's record words when the verdict was made (ExitText) — the same
            // verdict its exploreExit mark was made from (0: not judged)
            bool judged = !cur && rec == null && e != null && !e.DeadEnd && !e.Loop && JudgeExits && c.exploreExit != 0;
            var v = ExitValues.Of(cur, rec != null, rec?.Kind ?? ExitOutcome.Unknown, rec?.Visits ?? 0, e != null, e != null && e.DeadEnd, e != null && e.Loop, judged);
            c.exploreEntrance = e != null ? entrance != null && entrance(e) : cameFrom.HasValue && cameFrom.Value.Equals(gate);
            c.exploreVisits = v.Visits; c.exploreUnexplored = v.Unexplored;
            c.exploreDeadEndShape = v.ShapeDeadEnd; c.exploreMouth = e != null ? MouthOf(e) : new[] { gate.X, gate.Y, AITravelRules.DirIndex(at, gate) };
            c.exploreTo = e != null ? ExitRooms(map, area, e) : null;
        }
    }
    // an exit's mouth cells and the way out at each, x · y · dir in threes (AICandidate.exploreMouth)
    internal static int[] MouthOf(AIAreaRules.AreaExit e)
    {
        var m = new int[e.Mouth.Count * 3];
        for (int i = 0; i < e.Mouth.Count; i++) { m[i * 3] = e.Mouth[i].X; m[i * 3 + 1] = e.Mouth[i].Y; m[i * 3 + 2] = i < e.MouthOut.Count ? e.MouthOut[i] : -1; }
        return m;
    }
    // the ids of the rooms an exit leads into: a contact exit's neighbour; a corridor exit: every room its corridor touches
    // but the one it is offered for (AreaExit.ToArea is one of them only, and an index of this analysis)
    internal static int[] ExitRooms(AIAreaRules.Map map, AIAreaRules.Area area, AIAreaRules.AreaExit e)
    {
        if (map == null || e == null) return null;
        var ids = new List<int>();
        if (e.Kind == AIAreaRules.ExitKind.Contact) { if (e.ToArea >= 0 && e.ToArea < map.Areas.Count) { int id = AreaId(map.Areas[e.ToArea]); if (id != 0) ids.Add(id); } }
        else if (e.Kind == AIAreaRules.ExitKind.Connector && e.Connector >= 0 && e.Connector < map.Connectors.Count)
            foreach (int ai in map.Connectors[e.Connector].Areas)
            {
                if (area != null && ai == area.Index || ai < 0 || ai >= map.Areas.Count) continue;
                int id = AreaId(map.Areas[ai]); if (id != 0 && !ids.Contains(id)) ids.Add(id);
            }
        return ids.Count == 0 ? null : ids.ToArray();
    }
    public const int MaxExitRecords = 2000;   // 검수 S5: travel-memory.json stays bounded (least recently used dropped)
    private static void TrimExits(State s)
    {
        while (s.Exits.Count > MaxExitRecords)
        {
            string oldest = null; int seq = int.MaxValue;
            foreach (var kv in s.Exits) if (kv.Value.Seq < seq) { seq = kv.Value.Seq; oldest = kv.Key; }
            s.Exits.Remove(oldest);
        }
    }
    // 반복오류 A: how often this exit was taken outward (the record ExitFacts shows), for the order of the exit choices
    internal static int ExitVisits(AIAreaRules.AreaExit e) => BestExit(e.Gate, e.GateOut, e)?.Visits ?? 0;
    // the record an exit's facts come from: the latest one taken outward on any gate cell of the exit (null: none)
    private static ExitRecord BestExit(AITravelRules.Cell gate, int dir, AIAreaRules.AreaExit e = null)
    {
        var s = Ensure(); ExitRecord best = null;
        if (s.Exits.TryGetValue(ExitKey(gate, dir), out var r) && r.Visits > 0) best = r;
        if (e != null) for (int i = 0; i < e.Mouth.Count; i++) if (s.Exits.TryGetValue(ExitKey(e.Mouth[i], e.MouthOut[i]), out var m) && m.Visits > 0 && (best == null || m.Seq > best.Seq)) best = m;
        return best;
    }
    internal static List<AIAreaRules.AreaExit> OrderExits(List<AIAreaRules.AreaExit> exits, Func<AIAreaRules.AreaExit, bool> entrance)
    {
        var rows = new List<(int visits, bool entrance)>(exits.Count);
        foreach (var e in exits) rows.Add((ExitVisits(e), entrance != null && entrance(e)));
        var res = new List<AIAreaRules.AreaExit>(exits.Count);
        foreach (int i in AITravelRules.ExitOrder(rows)) res.Add(exits[i]);
        return res;
    }
    // 탐험 지도 판정 2026-11-11 (Core/AIExploreJudge.cs): the look over this character's observed map from the cell it
    // stands on — made again only when the map changed (MapRev) or the character is on another cell; every choice build
    // in between reads the same one. Known and new are judged by sight (the observed map alone; 사용자 지시 2026-11-11).
    internal static float LastJudgeMs; internal static int JudgeCount;
    // All exit verdicts for this build use the same travel capabilities.
    internal static void CaptureBoatMode(World server, Entity player)
    {
        var s = Ensure();
        s.JudgeBoatMode = WaterFrontier != null && (JudgeExits || AIBrain.Goal.kind == GoalKind.Gather)
            ? BoatMode?.Invoke(server, player) ?? 0 : 0;
    }
    internal static AIExploreJudge.Look Judge(AITravelRules.Cell at)
    {
        var s = Ensure();
        int mode = s.JudgeBoatMode;
        int edgeVer = AIEdge.PlanMutationVer;
        int nonewGen = _nonewGen;
        foreach (var j in s.Judges)
            if (j.BoatMode == mode)
                if (j.Look != null && j.Rev == s.MapRev && j.EdgeVer == edgeVer && j.NoNewGen == nonewGen && j.At.Equals(at)) return j.Look;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var slot = s.Judges[s.JudgeNext++ & 1];
        slot.BoatMode = mode;
        sbyte[] water = null;
        if (mode != 0)
        {
            const int r = AIExploreJudge.Radius, width = 2 * r + 1;
            water = new sbyte[width * width];
            for (int y = 0; y < width; y++)
                for (int x = 0; x < width; x++)
                {
                    var c = new AITravelRules.Cell(at.X + x - r, at.Y + y - r);
                    if (s.Why.TryGetValue(c, out byte code) && AIMapWhy.IsWater(code))
                        water[y * width + x] = OwnBoatAt?.Invoke(c.X, c.Y) == true ? (sbyte)2 : (sbyte)1;
                }
        }
        if (water == null) slot.Look = AIExploreJudge.LookFrom(at, s.Grid, AIExploreJudge.Radius, TestOnlyNothingNew);
        else slot.Look = AIExploreJudge.LookFrom(at, s.Grid, AIExploreJudge.Radius, TestOnlyNothingNew, water, mode == 2);
        slot.Rev = s.MapRev; slot.EdgeVer = edgeVer; slot.NoNewGen = nonewGen; slot.At = at;
        LastJudgeMs = (float)sw.Elapsed.TotalMilliseconds; JudgeCount++;
        return slot.Look;
    }
    // The verdicts go on the walking exits of an exploration goal only (other goals keep the exit's own record).
    internal static bool JudgeExits => AIBrain.Goal.kind == GoalKind.Explore || AIBrain.MoveScriptInCharge;   // 이동탐험 커밋 5: also the goto / home / grave steps the move rules are in charge of (off: the exploration goal only, as before)
    // One exit of a space: what a walk through it reaches without coming back through that space; gateSteps: the steps
    // on foot from 'at' to its gate.
    internal static AIExploreJudge.ExitVerdict ExitVerdict(AITravelRules.Cell at, AIAreaRules.Area area, AIAreaRules.AreaExit e, out int gateSteps)
    {
        var look = Judge(at);
        gateSteps = look.WalkSteps(e.Gate); if (gateSteps < 0) gateSteps = AIAreaRules.Dist(e.Gate, at);
        return look.Exit(e.Gate, c => area.Contains(c), area.Index + 1);
    }
    // A corridor way (no space): what a walk through 'next' reaches without coming back over the cell the character stands on.
    internal static AIExploreJudge.ExitVerdict WayVerdict(AITravelRules.Cell at, AITravelRules.Cell next) => Judge(at).Exit(next, c => c.Equals(at));
    internal static bool JudgeTravelExit => JudgeExits || S.JudgeBoatMode > 0;
    internal static int ExitMark(AIExploreJudge.ExitVerdict v) => !v.Judged ? 0 : v.New ? AIExploreJudge.ExitNew : AIExploreJudge.ExitKnown;
    // The exits of a space as choices under an exploration goal: those that lead to new ground first (the way in last
    // among them, then the shorter way), then the others in the order of OrderExits. Other goals: OrderExits as it is.
    internal static List<AIAreaRules.AreaExit> JudgedOrder(AITravelRules.Cell at, AIAreaRules.Area area, Func<AIAreaRules.AreaExit, bool> entrance)
    {
        var exits = OrderExits(area.Exits, entrance);
        if (!JudgeExits) return exits;
        var rows = new List<(bool isNew, int path, bool entrance)>(exits.Count);
        foreach (var e in exits) { var v = ExitVerdict(at, area, e, out int g); rows.Add((v.Judged && v.New, g + v.Steps, entrance != null && entrance(e))); }
        var res = new List<AIAreaRules.AreaExit>(exits.Count);
        foreach (int i in AIExploreJudge.ExitOrder(rows)) res.Add(exits[i]);
        return res;
    }
    // 반복오류 A: no walk from here shows anything new (AITravelRules.ClosedByWalk over this character's observed map)
    internal static bool ClosedSpace(int2 at, out int cells)
    {
        var s = Ensure();
        return AITravelRules.ClosedByWalk(Cell(at), c => s.Map.TryGetValue(c, out bool w) ? (w ? 1 : 0) : -1, AITravelRules.ClosedMaxCells, out cells);
    }

    // Read-only check for whether walking from `at` can reach unobserved ground without triggering a new Judge look.
    internal static bool PeekWalkOpen(int2 at, out bool walkOpen)
    {
        var s = Ensure();
        if (s.Map.Count == 0) { walkOpen = true; return true; }
        var cell = Cell(at);
        int edgeVer = AIEdge.PlanMutationVer;
        int nonewGen = _nonewGen;
        foreach (var j in s.Judges)
        {
            if (j.Look != null && j.Rev == s.MapRev && j.EdgeVer == edgeVer && j.NoNewGen == nonewGen && j.At.Equals(cell))
            {
                walkOpen = j.Look.Walk.New || !j.Look.WalkComplete;
                return true;
            }
        }
        walkOpen = !ClosedSpace(at, out _);
        return true;
    }
    // The fact part of an exit text: the latest result recorded on any gate cell of the exit taken outward, else what the
    // observed map says.
    // 가방상자 실기4 결함 1: a restart whose last run through this gate halted at the fork without a step is not offered again
    // 가방상자 실기5 고칠 것 2: for an AI standing on `at`, and for the corridor start (travel:explore) too; the bar ends when
    // the AI is on another cell, a later run through the gate moved or ended another way, or after 120 s — a ZeroStep record of
    // the member's failure memory (its way out; asked by the code for its own starts only: ZeroStep)
    internal static bool RestartOffered(AITravelRules.Cell gate, int dir, AITravelRules.Cell at) { AIWayLayer.Memory.BodyAt(at.X, at.Y); return !AIWayLayer.Memory.ZeroStepAt(gate.X, gate.Y, dir); }
    internal static void NoteZeroFork(AITravelRules.Cell gate, int dir, AITravelRules.Cell from, ExitOutcome kind, string outcome, int steps) => AIWayLayer.Memory.ZeroStep(gate.X, gate.Y, dir, (from.X, from.Y), ExitOutcomes.StoodHalt(kind) && steps == 0, outcome);
    internal static string ExitFacts(AITravelRules.Cell gate, int dir, AIAreaRules.AreaExit e = null)
    {
        var best = BestExit(gate, dir, e);
        if (best != null) return $"{best.Visits}번 감, 마지막: {best.Outcome}({best.Steps}칸).";
        if (e == null) return "미확인.";
        return e.DeadEnd ? "보이는 데까지 막다른 통로." : e.Loop ? "이 공간으로 돌아오는 통로." : e.ToArea >= 0 ? "다른 공간으로 이어짐(미탐색)." : "미탐색.";
    }
    // One exit as a choice text (short; the area line is said once in the question or the first choice).
    // area (탐험 지도 판정): the space the exit is offered for — under an exploration goal the verdict of the walk through it
    // takes the place of the exit's record ("N번 감, 마지막: …" / "…(미탐색)."): the record is about the gate cell, and a
    // space walked many times through other gate cells read "미탐색" (the 07:19 live run's wander inside the closed base).
    internal static string ExitText(AITravelRules.Cell from, AIAreaRules.AreaExit e, bool entrance = false, bool current = false, HostRef host = null, AIAreaRules.Area area = null)
    {
        string kind = e.Kind == AIAreaRules.ExitKind.Connector ? "통로" : e.Kind == AIAreaRules.ExitKind.Contact ? "이웃 공간 쪽" : "못 본 쪽";
        int d = AIAreaRules.Dist(e.Gate, from);
        // 사실 수정 2026-11-09 (재실기 #490 P082 "북서 통로 (27,-9) 1칸" from (27,-8)): the sector is the exit's side of the
        // space; when the gate lies another way from this AI it says so
        int rel = AIAreaRules.SectorOf(from, e.Gate);
        string relText = d > 0 && rel != e.Sector ? $"(방향은 공간 기준, 내 위치에서는 {AIAreaRules.SectorNames[rel]}쪽)" : "";
        string hostText = host == null ? "" : AIFollowFar.ExitHostNote(e.Gate.X, e.Gate.Y, from.X, from.Y, host.X, host.Y, AIAreaRules.SectorNames[AIAreaRules.SectorOf(from, new AITravelRules.Cell(host.X, host.Y))], host.Live);
        // 선택지 사실 결함 ⑥ (2026-11-10, trim #870 / #1264): the way in was walked the other way, so no outward record and the
        // map's "다른 공간으로 이어짐(미탐색)" — it leads back to where the AI just came from
        string facts = current ? "지금 가는 출구." : ExitFacts(e.Gate, e.GateOut, e);
        if (entrance && !current && (facts.EndsWith("(미탐색).", StringComparison.Ordinal) || facts == "미탐색.")) facts = "방금 지나온 공간으로 돌아감" + (e.ToArea >= 0 ? $"(공간 {e.ToArea})." : ".");
        if (area != null && JudgeExits)
        {
            var v = ExitVerdict(from, area, e, out int gateSteps);
            if (v.Judged) facts = (current ? "지금 가는 출구. " : "") + AIExploreJudge.ExitText(v, gateSteps);
        }
        return $"출구 {AIAreaRules.SectorNames[e.Sector]} {kind}{(entrance ? "(들어온 길)" : "")} ({e.Gate.X},{e.Gate.Y}) {d}칸{relText}. {facts}{hostText}";
    }
    // 사실 수정 2026-11-09: the host of a follow goal for the exit texts (the game's position, else the last seen one)
    internal sealed class HostRef { public int X, Y; public bool Live; }
    internal static HostRef FollowHost(World server, Entity player)
    {
        if (AIGoals.Goal.kind != GoalKind.Follow) return null;
        try
        {
            if (!AITeammates.Host(server, player, out _, out float3 hp, out _, out bool live, out _)) return null;
            var t = AIBody.TileOf(hp); return new HostRef { X = t.x, Y = t.y, Live = live };
        }
        catch { return null; }
    }

    public static List<AICandidate> Compose(World server, Entity player, AIObservation observation, List<AICandidate> candidates)
    {
        ObserveView(server, player);
        candidates.RemoveAll(c => c.kind == "explore");
        CaptureBoatMode(server, player);
        var pos = observation.pos; var at = Cell(AIBody.TileOf(pos));
        AIWayLayer.Memory.BodyAt(at.X, at.Y);   // the zero-step starts made on another cell let go (every build; ObserveView is at most every 0.5 s)
        bool riding = AIFastWalkRunner.RidingBoat(server, player);
        if (S.JudgeBoatMode > 0)
        {
            var look = Judge(at);
            if (look.WaterFront)
            {
                int2 t = Tile(look.WaterEnd);
                var candidate = WaterFrontier(t);
                if (!candidates.Exists(c => c.key == candidate.key)) candidates.Add(candidate);
            }
        }
        if (AIBody.Current is TravelSkill active && active.Status == SkillStatus.Running)
        {
            active.AddChoices(server, player, candidates);
            return candidates;
        }
        if (riding) return candidates;
        var map = Areas(at, true); var area = map.AreaAt(at);
        if (area != null)
        {
            // Populate the movement fields in the order given by JudgedOrder.
            int exitsFrom = candidates.Count;   // 이동탐험 커밋 4: the exits' value fields (FillExitValues below)
            var ordered = JudgedOrder(at, area, null);   // 반복오류 A: the less taken exits first; 탐험 지도 판정: under an exploration goal those that lead to new ground first
            for (int i = 0; i < ordered.Count; i++)
            {
                var e = ordered[i];
                candidates.Add(new AICandidate { kind = "explore", key = "travel:area:" + AreaId(area) + ":" + e.Gate, tile = Tile(e.Gate),
                    exploreDirection = AIAreaRules.SectorNames[e.Sector], progress = AIBrain.Goal.kind == GoalKind.Explore,
                    exploreExit = JudgeTravelExit ? ExitMark(ExitVerdict(at, area, e, out _)) : 0, exploreArea = AreaId(area) });
            }
            FillExitValues(candidates, exitsFrom, map, area, at);
            return candidates;
        }
        // In a corridor: the visible open neighbours.
        var tr = new AITileReader(server); var objects = AIObjects.BlockedInView(server, player, out _);
        int waysFrom = candidates.Count;
        foreach (var next in AITravelRules.Exits(at, null, p => AIVision.CanSee(pos, Tile(p)) && tr.Walkable(Tile(p)) && !objects.Contains(Tile(p))))
        {
            string dir = AITravelRules.Direction(at, next);
            if (!RestartOffered(next, AITravelRules.DirIndex(at, next), at)) continue;   // 가방상자 실기5 고칠 것 2
            var way = JudgeTravelExit ? WayVerdict(at, next) : default(AIExploreJudge.ExitVerdict);   // 탐험 지도 판정
            candidates.Add(new AICandidate { kind = "explore", key = "travel:explore:" + at + ":" + next,
                tile = Tile(next), exploreDirection = dir, progress = AIBrain.Goal.kind == GoalKind.Explore, exploreExit = ExitMark(way) });
        }
        FillExitValues(candidates, waysFrom, null, null, at);
        return candidates;
    }
    public static AISkill Make(AICandidate candidate) => new TravelSkill(candidate.tile) { Key = candidate.key };
    public static string Stale(World server, Entity player, AICandidate c)
    {
        if (c.kind == "travel_turn")
        {
            if (!(AIBody.Current is TravelSkill current) || current.Status != SkillStatus.Running || current.Run != c.run)
                return "출구를 질문한 탐색 실행이 바뀜";
            return current.ValidateTurn(server, player, c);
        }
        var pos = AIBody.Pos(server, player); var at = Cell(AIBody.TileOf(pos)); var target = Cell(c.tile);
        var area = Areas(at)?.AreaAt(at);
        if (area != null && area.Exits.Exists(e => e.Has(target))) return null;
        if (c.key != null && c.key.StartsWith("travel:area:", StringComparison.Ordinal)) return "고른 출구가 지금 이 공간의 출구로 보이지 않음";
        if (Math.Abs(at.X - target.X) + Math.Abs(at.Y - target.Y) > 1 || !AIVision.CanSee(pos, c.tile)) return "출발 위치 또는 보이는 통로가 바뀜";
        var tr = new AITileReader(server);
        return (AIFastWalkRunner.RidingBoat(server, player) ? AITravel.Navigable(tr, c.tile) : tr.Walkable(c.tile)) && !AIObjects.BlockedInView(server, player, out _).Contains(c.tile) ? null : "선택한 통로가 지금 막힘";
    }
    public static bool TryApplyTurn(World server, Entity player, AICandidate c, out string why)
    {
        why = Stale(server, player, c);
        if (why != null) return false;
        if (!(AIBody.Current is TravelSkill current)) { why = "탐색 실행 없음"; return false; }
        current.ReserveTurn(c); return true;
    }
}

// Follow a connector until a branch or an area needs a new choice. While the script
// selects an exit, the body can move inside the area and then wait at its centre.
public sealed class TravelSkill : AISkill
{
    private enum Mode { Cross, Follow, Wander, Wait }
    // Origin (최종 검수 G2): the area centre the exit was offered from. A chosen unseen side keeps its Sector seen from this
    // fixed point, so following it never turns the bearing step by step.
    private sealed class Choice { public AIAreaRules.ExitKind Kind; public int Sector, Out; public AITravelRules.Cell Gate, Origin; }
    public const float NavTolerance = 0.3f;
    public const int WanderStep = 3;           // look-around points this far from the area centre (core cells only)
    public const float EdgeWaitSeconds = 1f;   // standing at the seen edge this long with nothing new = cannot see ahead
    private Mode _mode;
    private readonly int2 _first;
    private AITravelRules.Cell _at, _prevCell, _lastOutside;
    private bool _started, _halted, _leftArea;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private AITravelRules.Cell _navTarget;
    internal int2? ActiveNavTarget => _walk.Active ? AITravel.Tile(_navTarget) : (int2?)null;
    internal IReadOnlyList<int2> ActiveNavPath => _walk.Active ? _walk.PathTiles : null;
    public override bool IsWalkSkill => true;
    private string _haltObservationKey, _haltObservationReason;
    private int _visitArea;                 // the area of the current visit (id; 0 = none)
    // 최종 검수 G1: the visit and the asked area follow cells, not ids — a recomputation can relabel the area under the
    // character (a split leaves the id with the larger part, a merge keeps the older id) without anything being crossed.
    // _visitCell: the last cell walked inside the visit area; _askedCell: the cell the question was asked for (the
    // entrance of an area asked ahead, or where the character stood); _visitIds: every id this visit has had.
    private AITravelRules.Cell _visitCell, _askedCell; private readonly HashSet<int> _visitIds = new HashSet<int>();
    private AIAreaRules.Map _trackedMap;
    // the question about one area's exits (one per visit)
    private int _askedArea, _askCount, _askedAhead;
    private string _askToken, _askKey, _askReason;
    private readonly Dictionary<string, Choice> _offered = new Dictionary<string, Choice>();
    private Choice _reserved; private string _reservedToken;
    // crossing to an exit
    private Choice _crossing; private AIAreaRules.Map _crossMap;
    // following a connector: came from _entry, heading through _firstCell
    private AITravelRules.Cell _entry, _firstCell; private float _edgeSince = -1f;
    private bool _forkStep;   // 가방상자 실기4 결함 1: the one step into the first cell before a fork is said was tried
    private List<AITravelRules.Cell> _along = new List<AITravelRules.Cell>(); private AIAreaRules.Map _alongMap; private AITravelRules.Cell _alongFrom, _alongTo;   // cached walk along the connector
    // walking into the area while the answer is on the way
    private readonly List<AITravelRules.Cell> _wander = new List<AITravelRules.Cell>(); private int _wanderIndex;
    // the exit record this run is writing (gate, steps walked since)
    private bool _branchOpen; private AITravelRules.Cell _branchGate; private int _branchDir, _branchSteps;
    // 실기 9판 B3: the last cell walked in the area this visit left, and when (AITravelRules.BounceBack); entry diagnostics
    private AITravelRules.Cell _leaveCell; private float _leaveAt = -1f;
    private AITravelRules.Cell? _stepBackSaid;   // 이동탐험 검수 4b: the cell the last step-back line was said for (null without the move rules)
    private float _visitAt = -1f; private AITravelRules.Cell? _dipSaid;   // 이동탐험 실기 1 D1: the last tick in the room of this visit; the cell the last cross-dip line was said for
    private float _followLeftAt = -1f;   // 이동탐험 검수 4: when this run, following a corridor, first stepped out of its room (-1: not following / not out)
    private readonly AITravelRules.EntryDiagState _entryDiag = new AITravelRules.EntryDiagState();

    public TravelSkill(int2 first) { _first = first; Name = "통로 탐색"; SetWorkKey("travel:explore:" + first.x + "," + first.y, FailureWorkKeyFact.AtTile("travel:explore:#,#", first.x, first.y)); }
    // Walking (crossing, following or walking into the area while asked) — not halted and not standing to wait.
    public bool Moving => _started && !_halted && _mode != Mode.Wait && Status == SkillStatus.Running;
    // Standing in an area for the exit answer. 2026-11-08 user decision: no "continue" here (it only kept the body standing).
    public bool WaitingForExit => _started && !_halted && _mode == Mode.Wait && Status == SkillStatus.Running;
    // At a dead end, a fork, a loop or the dark edge, wait for the script's next action.
    public bool Halted => _started && _halted && Status == SkillStatus.Running;
    // 이동탐험 커밋 4 (설계 2-3 (나)): why the run stands, as a value — the kind the place that halted it told (Halt; the move rules
    // get each halt as it happens: AIWayLayer.Ended)
    internal MoveHalt HaltWhy => Halted ? _haltKind : MoveHalt.None;
    internal int VisitArea => _visitArea;
    internal int AskedArea => _askedArea;

    public override bool Start(World server, Entity player, float now)
    {
        AITravel.ObserveView(server, player, true);
        _at = _prevCell = _lastOutside = AITravel.Cell(AIBody.TileOf(AIBody.Pos(server, player)));
        var target = AITravel.Cell(_first);
        var map = AITravel.Areas(_at, true); var area = map.AreaAt(_at);
        _started = true; _trackedMap = map;
        if (area != null)
        {
            int id = AITravel.AreaId(area); _visitArea = id; _visitCell = _askedCell = _at; _visitIds.Clear(); _visitIds.Add(id);
            if (id != 0 && AITravel.AreaVisits(id) == 0) AITravel.NoteAreaVisit(id);
            var e = area.Exits.Find(x => x.Has(target));
            if (e != null)
            {
                // a start choice of this area's exit: its exits stay offered under one token while crossing (no question)
                NewToken(id);
                OpenBranch(e.Gate, e.GateOut); BeginCross(server, player, now, ChoiceOf(e, area.Centre), map);
                return true;
            }
        }
        if (Math.Abs(_at.X - target.X) + Math.Abs(_at.Y - target.Y) != 1 || !VisibleOpen(server, player, target))
        { Status = SkillStatus.Failed; Reason = "선택한 출발 통로가 지금 열려 있지 않음"; return false; }
        OpenBranch(target, AITravelRules.DirIndex(_at, target));
        BeginFollow(_at, target);
        NavTo(server, player, now, target);
        return true;
    }
    private static Choice ChoiceOf(AIAreaRules.AreaExit e, AITravelRules.Cell origin) => new Choice { Kind = e.Kind, Sector = e.Sector, Gate = e.Gate, Out = e.GateOut, Origin = origin };
    private void NewToken(int areaId)
    {
        _askedArea = areaId; _askCount++; _askToken = areaId + "#" + Run + "#" + _askCount;
        _reserved = null; _reservedToken = null; _offered.Clear();
    }
    // 최종 검수 G1: a new analysis may give the visit area or the asked area another id with nothing crossed. The visit
    // keeps going under the id of the area that now holds its last walked cell (one visit: no question, the crossing,
    // the token and a reserved answer stay, no exit record); the asked area under the id of the area that holds the cell
    // it was asked for (the question about the visit area moves with the visit). Exits that came with a merge are simply
    // in the area's list at the next question, like exits seen while crossing.
    private void Track(AIAreaRules.Map map)
    {
        if (map == null || map == _trackedMap) return;
        _trackedMap = map;
        int oldVisit = _visitArea;
        if (_visitArea != 0)
        {
            int v = AITravel.AreaId(map.AreaAt(_visitCell));
            if (v != 0 && v != _visitArea)
            {
                if (_visitIds.Add(v)) AITravel.NoteAreaVisit(v);   // this visit counts once for each id it has had
                _visitArea = v;
            }
        }
        if (_askedArea != 0)
        {
            int a = _askedArea == oldVisit ? _visitArea : AITravel.AreaId(map.AreaAt(_askedCell));
            if (a != 0 && a != _askedArea) { if (_askedAhead == _askedArea) _askedAhead = a; _askedArea = a; }
        }
    }
    private void OpenBranch(AITravelRules.Cell gate, int dir)
    {
        CloseBranch("결과 전에 다른 출구를 고름", ExitOutcome.Aborted, true);
        _branchOpen = true; _branchGate = gate; _branchDir = dir; _branchSteps = 0;
        AITravel.NoteExitTaken(gate, dir);
    }
    private void CloseBranch(string outcome, ExitOutcome kind, bool aborted = false)
    {
        if (!_branchOpen) return;
        _branchOpen = false;
        AITravel.NoteExitResult(_branchGate, _branchDir, outcome, kind, _branchSteps, aborted);
        if (!aborted) AITravel.NoteZeroFork(_branchGate, _branchDir, _at, kind, outcome, _branchSteps);
        if (kind == ExitOutcome.Passed) AIWayLayer.Memory.Passed(_branchGate.X, _branchGate.Y, _branchDir);   // gone through into a space: that way out's failures let go
    }
    private bool VisibleOpen(World server, Entity player, AITravelRules.Cell p)
        => VisiblePredicate(server, player)(p);
    private Func<AITravelRules.Cell, bool> VisiblePredicate(World server, Entity player)
    {
        var pos = AIBody.Pos(server, player); var tr = new AITileReader(server);
        var blocked = AIObjects.BlockedInView(server, player, out _);
        bool onBoat = AIFastWalkRunner.RidingBoat(server, player);
        var cache = new Dictionary<AITravelRules.Cell, bool>();
        return p =>
        {
            if (cache.TryGetValue(p, out bool open)) return open;
            var tile = AITravel.Tile(p);
            open = AIVision.CanSee(pos, tile) && (onBoat ? AITravel.Navigable(tr, tile) : tr.Walkable(tile)) && !blocked.Contains(tile);
            cache[p] = open; return open;
        };
    }
    private void NavTo(World server, Entity player, float now, AITravelRules.Cell target)
    {
        if (_walk.Active && _navTarget.Equals(target)) return;
        _walk.Stop(); _walk.Start(server, player, AITravel.Tile(target), NavTolerance, now);
        _navTarget = target;
    }
    private void BeginCross(World server, Entity player, float now, Choice choice, AIAreaRules.Map map)
    {
        _mode = Mode.Cross; _crossing = choice; _crossMap = map; _crossArrivalMap = null; _edgeSince = -1f;
        NavTo(server, player, now, choice.Gate);
    }
    private void BeginFollow(AITravelRules.Cell entry, AITravelRules.Cell first)
    {
        _mode = Mode.Follow; _entry = entry; _firstCell = first; _leftArea = false; _edgeSince = -1f; _forkStep = false;
    }
    private void BeginWander(World server, Entity player, float now, AIAreaRules.Area area)
    {
        // 이동탐험 커밋 4 (설계 2-3 0, (다)): while the move rules decide the exit question is answered at the next look — no walk
        // to the middle and once around while the answer is on its way; the body stands where it came in
        if (AIBrain.MoveScriptInCharge) { _mode = Mode.Wait; _walk.Stop(); return; }
        _mode = Mode.Wander; _wander.Clear(); _wanderIndex = 0;
        _wander.Add(area.Centre);
        // once around the core near the centre: core cells (2+ from every wall) not within 2 of any exit mouth or unseen edge
        foreach (var d in AITravelRules.Directions)
        {
            var p = new AITravelRules.Cell(area.Centre.X + d.X * WanderStep, area.Centre.Y + d.Y * WanderStep);
            if (!area.Junction && area.IsCore(p) && !area.Exits.Exists(e => e.Near(p, 2))) _wander.Add(p);
        }
        if (_wander.Count > 1) _wander.Add(area.Centre);
        if (_wander[0].Equals(_at) && _wander.Count == 1) { _mode = Mode.Wait; _walk.Stop(); return; }
        NavTo(server, player, now, _wander[0]);
    }
    // Ask once per area visit (no floor: AIBrain.MarkAreaQuestion); a later arrival in the same area asks again.
    private void Ask(AIAreaRules.Area area, AITravelRules.Cell cell, string why)
    {
        NewToken(AITravel.AreaId(area)); _askedCell = cell;
        // 최종 검수 S3: no area facts in the question itself — an area seen in part when asked (kind, size, exit count) can
        // differ by the time the call is prepared; the summary goes with the first exit choice, made at preparation (AddChoices)
        _askKey = "area:" + _askToken; _askReason = why + ". 공간 요약과 출구는 출구 후보에 있음.";
        AIBrain.MarkAreaQuestion();
        ObserveOnce(_askKey, _askReason, lowerOnly: true);
    }
    // 이동탐험 실기 1 D1: the exit being crossed to leads into 'area' — its gate is a cell of it (a contact exit's gate is the
    // neighbour's cell), or it is the contact exit into it. Not known: true (a step there is a visit, as before)
    private bool CrossLeadsInto(AIAreaRules.Map map, AIAreaRules.Area area)
    {
        if (map == null || area == null || _crossing == null) return true;
        if (map.AreaAt(_crossing.Gate) == area) return true;
        var e = Resolve(AITravel.AreaById(map, _visitArea), _crossing);
        return e != null && e.Kind == AIAreaRules.ExitKind.Contact && e.ToArea == area.Index;
    }
    // A chosen passage (connector or neighbouring area) as the area looks now: the exit holding its gate, else the same
    // kind within 3 cells and one sector (a gate moves a cell or two as more is seen).
    private static AIAreaRules.AreaExit Resolve(AIAreaRules.Area area, Choice ch)
    {
        if (area == null || ch == null || ch.Kind == AIAreaRules.ExitKind.Frontier) return null;
        AIAreaRules.AreaExit best = null; int bd = int.MaxValue;
        foreach (var e in area.Exits)
        {
            if (e.Kind != ch.Kind) continue;
            if (e.Has(ch.Gate)) return e;
            int d = AIAreaRules.Dist(e.Gate, ch.Gate);
            if (AIAreaRules.SectorGap(e.Sector, ch.Sector) <= 1 && d <= 3 && d < bd) { bd = d; best = e; }
        }
        return best;
    }
    // 최종 검수 G2: a chosen unseen side is the unknown edge of the area in the chosen sector seen from the fixed origin
    // (the same 45° wedge the exit was grouped by when offered: SectorOf(origin, cell) == Sector). Its nearest cell to
    // 'from' is the next place to walk to; none = that side has been seen to its end. The bearing is never re-based.
    private static bool FrontierTarget(AIAreaRules.Area area, Choice ch, AITravelRules.Cell from, AITravelRules.Cell? not, out AITravelRules.Cell cell, out int dir)
    {
        cell = default; dir = 0; int bd = int.MaxValue;
        if (area == null || ch == null) return false;
        foreach (var e in area.Exits)
        {
            if (e.Kind != AIAreaRules.ExitKind.Frontier) continue;
            for (int i = 0; i < e.Mouth.Count; i++)
            {
                var c = e.Mouth[i];
                if (not.HasValue && c.Equals(not.Value) || AIAreaRules.SectorOf(ch.Origin, c) != ch.Sector) continue;
                int d = AIAreaRules.Dist(c, from);
                if (d < bd || d == bd && (c.Y < cell.Y || c.Y == cell.Y && c.X < cell.X)) { bd = d; cell = c; dir = e.MouthOut[i]; }
            }
        }
        return bd != int.MaxValue;
    }
    // The user-approved continuation of a chosen unseen side that has been seen to its end: the passages on that side —
    // connector or neighbouring-area exits whose gate is in the chosen sector from the same origin (the chosen 45° wedge
    // only, ±22.5° of the chosen bearing; a passage in a neighbouring wedge is not counted), not the way in. Exactly one
    // is the way on; none or several = stop and ask (the script does not choose).
    private List<AIAreaRules.AreaExit> SidePassages(AIAreaRules.Map map, AIAreaRules.Area area, Choice ch)
    {
        var side = new List<AIAreaRules.AreaExit>();
        if (area == null || ch == null) return side;
        foreach (var e in area.Exits)
            if (e.Kind != AIAreaRules.ExitKind.Frontier && AIAreaRules.SectorOf(ch.Origin, e.Gate) == ch.Sector && !IsEntrance(map, e)) side.Add(e);
        return side;
    }
    private bool IsEntrance(AIAreaRules.Map map, AIAreaRules.AreaExit e) => AIAreaRules.IsEntrance(map, e, _lastOutside, _at);
    public void AddChoices(World server, Entity player, List<AICandidate> candidates)
    {
        var map = AITravel.Areas(_at);
        Track(map);
        if (_halted)
        {
            // 반복오류 2026-11-11 (D, 실기 07:19 t621-627: a restart offered from the cell the run halted on while the body
            // stood on the next cell was dropped 18 times in a row as '출발 위치 또는 보이는 통로가 바뀜' and offered again): a
            // halted run does not track the body (Tick returns before it reads the cell), so the restarts are made from
            // where the body stands now, and one the start check (AITravel.Stale) would drop is not offered.
            var here = AITravel.Cell(AIBody.TileOf(AIBody.Pos(server, player)));
            if (!here.Equals(_at)) { map = AITravel.Areas(here); Track(map); }
            var restarts = new List<AICandidate>();
            var area = map?.AreaAt(here);
            if (area != null)
            {
                foreach (var e in AITravel.JudgedOrder(here, area, x => IsEntrance(map, x)))   // 반복오류 A: the way in last, the less taken first; 탐험 지도 판정: new ground first
                    if (AITravel.RestartOffered(e.Gate, e.GateOut, here))   // D: a gate whose last run halted without a step (실기5 고칠 것 2의 bar)
                    restarts.Add(new AICandidate { kind = "explore", key = "travel:restart:" + Run + ":" + e.Gate, tile = AITravel.Tile(e.Gate), progress = AIBrain.Goal.kind == GoalKind.Explore,
                        exploreExit = AITravel.JudgeTravelExit ? AITravel.ExitMark(AITravel.ExitVerdict(here, area, e, out _)) : 0, exploreArea = AITravel.AreaId(area) });
            }
            else
                foreach (var exit in AITravelRules.Exits(here, null, VisiblePredicate(server, player)))
                    if (AITravel.RestartOffered(exit, AITravelRules.DirIndex(here, exit), here))   // 가방상자 실기4 결함 1 / 실기5 고칠 것 2 (the bar, from the cell the body stands on); 반복오류 D: every halt without a step
                    {
                    var way = AITravel.JudgeTravelExit ? AITravel.WayVerdict(here, exit) : default(AIExploreJudge.ExitVerdict);   // 탐험 지도 판정
                    restarts.Add(new AICandidate { kind = "explore", key = "travel:restart:" + Run + ":" + exit, tile = AITravel.Tile(exit), progress = AIBrain.Goal.kind == GoalKind.Explore, exploreExit = AITravel.ExitMark(way) });
                    }
            // 이동탐험 커밋 4: the value fields (설계 4-2); a corridor way back to the cell the run came from is the way in for the
            // move rules only (2-3 (가), 9: the ways on are picked among)
            var cameFrom = here.Equals(_at) ? _prevCell : _at;
            AITravel.FillExitValues(restarts, 0, map, area, here, x => IsEntrance(map, x), null, AIBrain.MoveScriptInCharge && !cameFrom.Equals(here) ? cameFrom : (AITravelRules.Cell?)null);
            foreach (var c in restarts) if (AITravel.Stale(server, player, c) == null) candidates.Add(c);
            return;
        }
        // Keep offering exits while crossing so the script can revise the route.
        var asked = _askToken == null ? null : AITravel.AreaById(map, _askedArea);
        if (asked == null) return;
        int turnsFrom = candidates.Count;
        foreach (var e in AITravel.JudgedOrder(_at, asked, x => _askedArea == _visitArea && IsEntrance(map, x)))   // 반복오류 A: the way in last, the less taken first; 탐험 지도 판정: new ground first
        {
            string key = "travel:turn:" + Run + ":" + _askToken + ":" + e.Gate;
            _offered[key] = ChoiceOf(e, asked.Centre);
            candidates.Add(new AICandidate { kind = "travel_turn", key = key, run = Run, tile = AITravel.Tile(e.Gate), actionMode = _askToken, progress = true,
                exploreExit = AITravel.JudgeTravelExit ? AITravel.ExitMark(AITravel.ExitVerdict(_at, asked, e, out _)) : 0, exploreArea = AITravel.AreaId(asked),
                exploreDirection = AIAreaRules.SectorNames[e.Sector] });
        }
        // 이동탐험 커밋 4: the value fields. For the move rules the way in of a room asked ahead is known too — the exit whose
        // corridor (or neighbouring room) the body is in now: walked, it turns the run round (넘겨받은 결함 2, fix13 L8: the exit
        // (-38,51) of room 445 picked from the corridor that leads into it, then (-45,50) of 441, in turn). The text is as it was.
        // while the move rules are in charge — the gather rows do not read the value
        bool aheadIn = _askedArea != _visitArea && AIBrain.MoveScriptInCharge;
        AITravel.FillExitValues(candidates, turnsFrom, map, asked, _at, x => _askedArea == _visitArea ? IsEntrance(map, x) : aheadIn && AIAreaRules.IsEntrance(map, x, _at, asked.Centre),
            x => _mode == Mode.Cross && _crossing != null && x.Has(_crossing.Gate));
    }
    public string ValidateTurn(World server, Entity player, AICandidate c)
    {
        if (_halted) return "탐색이 멈춰 새 수단 판단이 필요함";
        if (c.actionMode != _askToken || !_offered.TryGetValue(c.key ?? "", out var ch)) return "질문한 공간 출구 목록이 바뀜";
        var map = AITravel.Areas(_at, true); Track(map);
        var area = AITravel.AreaById(map, _askedArea);
        return Way(map, area, ch, _at) != null ? null : "고른 출구가 지금 그 공간의 출구로 보이지 않음";
    }
    // Where a chosen exit is crossed to now: the passage itself, or for an unseen side its nearest edge cell in the chosen
    // wedge, or (that side seen to its end) its one passage. null = the chosen exit is not there any more.
    private Choice Way(AIAreaRules.Map map, AIAreaRules.Area area, Choice ch, AITravelRules.Cell from)
    {
        if (area == null || ch == null) return null;
        if (ch.Kind != AIAreaRules.ExitKind.Frontier)
        {
            var e = Resolve(area, ch);
            return e == null ? null : ChoiceOf(e, ch.Origin);
        }
        if (FrontierTarget(area, ch, from, null, out var cell, out int dir))
            return new Choice { Kind = ch.Kind, Sector = ch.Sector, Origin = ch.Origin, Gate = cell, Out = dir };
        var side = SidePassages(map, area, ch);
        return side.Count == 1 ? ChoiceOf(side[0], ch.Origin) : null;
    }
    public void ReserveTurn(AICandidate c)
    {
        if (c.key != null && _offered.TryGetValue(c.key, out var ch)) { _reserved = ch; _reservedToken = c.actionMode; _choiceKey = MoveRunState.ExKeyOf("explore", c.key, c.tile.x, c.tile.y); }
    }
    // the leave-out key of the exit choice this run carries out now: its own start, or the exit answer it took ("exit:x,y")
    private string _choiceKey;
    internal string ChoiceKey => _choiceKey ?? MoveRunState.RunExitKey(Key) ?? Key ?? "";
    private void ObserveStopped(string key, string reason)
    {
        _haltObservationKey = key;
        _haltObservationReason = reason;
        ObserveOnce(key, reason, lowerOnly: true);
    }
    // why the run stands, told by the place that halted it (HaltWhy)
    private MoveHalt _haltKind;
    // words: the halt's reason made with the walk's failure (the navigator's halt); null — the reason alone. corridor: the connector
    // of a dead end or a loop (its cells go with the halt)
    private BodyInput Halt(World server, MoveHalt kind, string outcome, string key, string reason, WalkFailWords words = null, AIAreaRules.Connector corridor = null)
    {
        _halted = true; _walk.Stop();
        _haltKind = kind;
        var e = new WalkEnd
        {
            RunKey = Key ?? "", Skill = Name ?? "", Tag = Tag ?? "", Run = Run, ChoiceKey = ChoiceKey, Status = WalkEndStatus.Halted, Halt = kind,
            HaltId = Run + ":" + key, Place = HaltPlace(), At = (_at.X, _at.Y), AtKnown = true, Room = _visitArea, Reason = reason ?? "",
            FailKey = words != null ? words.KeyFor(reason) : reason ?? "", FailHead = words != null ? words.HeadFor(reason) : reason ?? "",
            NavFail = words?.NavFail ?? NavFail.None, NoWay = words?.NoWay, Mouth = HaltMouth(),
            SideEnd = (kind == MoveHalt.SideNone || kind == MoveHalt.DarkEdge) && _crossing != null && _crossing.Kind == AIAreaRules.ExitKind.Frontier ? (_crossing.Gate.X, _crossing.Gate.Y) : ((int x, int y)?)null,
        };
        if (corridor != null) { var cs = new List<(int x, int y)>(corridor.Cells.Count); foreach (var c in corridor.Cells) cs.Add((c.X, c.Y)); e.Corridor = cs.ToArray(); }
        CloseBranch(outcome, ExitOutcomes.OfHalt(kind));
        AITravel.SaveAtMoveEnd();   // 2차 검수 반영: the move stopped — its last exit result to disk
        ObserveStopped(key, reason);
        AIWayLayer.Ended(e);
        return BodyInput.Idle;
    }
    // where the halted run was going: the open branch's gate and outward step, else the gate cell its key names (direction not known)
    private WalkPlace HaltPlace()
    {
        if (_branchOpen) return new WalkPlace { Kind = WalkPlaceKind.Exit, X = _branchGate.X, Y = _branchGate.Y, Dir = _branchDir };
        string ek = MoveRunState.RunExitKey(Key);
        if (ek == null) return default;
        var sp = ek.Substring(5).Split(',');
        return new WalkPlace { Kind = WalkPlaceKind.Exit, X = int.Parse(sp[0]), Y = int.Parse(sp[1]), Dir = -1 };
    }
    // the mouth cells of the exit the open branch went out by, as the visit's space has it now (each with its way out); not found:
    // the branch's gate and way out alone; no open branch: null
    private (int x, int y, int dir)[] HaltMouth()
    {
        if (!_branchOpen) return null;
        try
        {
            var visit = AITravel.AreaById(AITravel.Areas(_at), _visitArea);
            var e = visit?.Exits.Find(x => x.Has(_branchGate));
            if (e != null && e.Mouth.Count > 0)
            {
                var m = new (int x, int y, int dir)[e.Mouth.Count];
                for (int i = 0; i < e.Mouth.Count; i++) m[i] = (e.Mouth[i].X, e.Mouth[i].Y, i < e.MouthOut.Count ? e.MouthOut[i] : -1);
                return m;
            }
        }
        catch (Exception x) { AIPlayerSpikeMod.LogError("travel: the halt's exit mouth not read", x); }
        return new[] { (_branchGate.X, _branchGate.Y, _branchDir) };
    }
    private BodyInput TakeReserved(World server, Entity player, float now, AIAreaRules.Map map)
    {
        var ch = _reserved; _reserved = null; _reservedToken = null;
        var way = Way(map, AITravel.AreaById(map, _visitArea), ch, _at);
        // 막힘 말 나누기 (사용자 결정 2026-11-15, gpt막힘조사 ③): the analysis no longer holds the exit — no wall or collision was read
        if (way == null) return Halt(server, MoveHalt.Gone, ExitOutcomes.OutcomeWord(MoveHalt.Gone), "gone:" + ch.Gate, "고른 출구가 지금 공간 분석에서 이 공간의 출구로 보이지 않음(모양이 바뀜, 벽·막힘을 확인한 것은 아님). 다른 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
        OpenBranch(way.Gate, way.Out); BeginCross(server, player, now, way, map);
        return NavStep(server, player, now);
    }
    // One navigator tick toward the current target; Arrived/Failed are returned to the mode logic.
    private WalkStatus NavTick(World server, Entity player, float now, out BodyInput input)
    {
        input = BodyInput.Idle;
        if (!_walk.Active) return WalkStatus.Arrived;
        var r = _walk.Step(server, player, now, out input, holdSlot: -1);
        if (r != WalkStatus.Moving) _walk.Stop();
        return r;
    }
    private BodyInput NavStep(World server, Entity player, float now)
    {
        var r = NavTick(server, player, now, out var input);
        if (r == WalkStatus.Moving) return input;
        if (r == WalkStatus.Failed)
        {
            var w = _walk.Words("탐색 이동 실패: ", ". 다음 수단은 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
            return Halt(server, MoveHalt.NavFail, ExitOutcomes.OutcomeWord(MoveHalt.NavFail), "nav:" + _navTarget + ":" + _walk.FailKey, w.Reason, w);
        }
        return BodyInput.Idle;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (AITestControl.Held) return BodyInput.Idle;   // TEST ONLY /ai hold: no walking in, crossing, following or area question (the body also stops the run)
        AITravel.ObserveView(server, player);
        if (_halted)
        {
            ObserveOnce(_haltObservationKey, _haltObservationReason, lowerOnly: true);
            return BodyInput.Idle;
        }
        var here = AITravel.Cell(AIBody.TileOf(AIBody.Pos(server, player)));
        if (!here.Equals(_at)) { _branchSteps += AIAreaRules.Dist(here, _at); _prevCell = _at; _at = here; }   // a step counts when walked (검수 S5)
        var map = AITravel.Areas(here);
        Track(map);
        var area = map?.AreaAt(here); int id = AITravel.AreaId(area);
        if (area == null && map?.ConnectorAt(here) != null) { _lastOutside = here; if (_mode == Mode.Follow) _leftArea = true; }
        // 이동탐험 검수 4 (넘겨받은 결함 2의 원인 나): when the run following a corridor first left its room (its own clock: _leaveAt is BounceBack's)
        if (!(_mode == Mode.Follow && _leftArea && AIBrain.MoveScriptInCharge)) _followLeftAt = -1f; else if (_followLeftAt < 0f) _followLeftAt = now;   // -1 always when move rules are not in charge

        // entering an area: another area, or any area again after following a connector out of it (a new visit). A relabel
        // of the area under the character is not an entry (Track above).
        bool entering = area != null && id != 0 && (id != _visitArea || _mode == Mode.Follow && _leftArea), bounce = false;
        // 이동탐험 검수 4 (fix13 L8 'TRAVEL-ENTER repeat 441<->441'): only while the move rules decide — a run following a corridor
        // that steps back on a cell of the room it has just left (the corridor runs along it) is not a new visit: no new
        // question, the answer already given for the room ahead is kept, the corridor is followed on. Later or deeper it is
        // one (AITravelRules.FollowReentry: BounceBack's time and cells). The gather script keeps its own rule
        // (AIBrain.MoveScriptInCharge — this test and its clock above together)
        if (entering && id == _visitArea && _mode == Mode.Follow && AIBrain.MoveScriptInCharge
            && AITravelRules.FollowReentry(true, id, _visitArea, _followLeftAt < 0f ? -1f : now - _followLeftAt, AIAreaRules.Dist(here, _visitCell)))
        {
            // 검수 4b: one line per cell stepped back on (only on this way: the move rules in charge), to count it in a live run
            if (!_stepBackSaid.HasValue || !_stepBackSaid.Value.Equals(here))
            {
                _stepBackSaid = here;
                AIPlayerSpikeMod.Log($"TRAVEL-ENTER {_visitArea}->{id} at ({here.X},{here.Y}) mode={_mode} step-back-ignored (left {now - _followLeftAt:F1}s ago, {AIAreaRules.Dist(here, _visitCell)} cell from ({_visitCell.X},{_visitCell.Y}))");
            }
            entering = false;
        }
        // 이동탐험 실기 1 D1 (B1 ex2-a 514.6~516.3, B2 ex2-a 519.3~520.1 · ex2-corr 679.7~681.2: rooms 447 and 467/748 side by
        // side, the crossing of one to its exit stepped on (-26,64) / (-27,64) of the other — a new question every 0.3 s, each
        // answered with an exit the walk to which stepped back; B2 ex3-far 463.0: 5 → (42,-31) of 2): only while the move rules
        // decide — crossing the room of this visit to an exit that does not lead into the room stepped on, a step on that room's
        // cell within BounceSeconds and BounceCells of the last cell walked in this room is no new visit (AITravelRules.CrossDip)
        if (entering && id != _visitArea && _mode == Mode.Cross && _crossing != null && AIBrain.MoveScriptInCharge
            && AITravelRules.CrossDip(true, CrossLeadsInto(map, area), _visitAt < 0f ? -1f : now - _visitAt, AIAreaRules.Dist(here, _visitCell)))
        {
            if (!_dipSaid.HasValue || !_dipSaid.Value.Equals(here))
            {
                _dipSaid = here;
                AIPlayerSpikeMod.Log($"TRAVEL-ENTER {_visitArea}->{id} at ({here.X},{here.Y}) mode={_mode} cross-dip-ignored (crossing to ({_crossing.Gate.X},{_crossing.Gate.Y}), {now - _visitAt:F1}s and {AIAreaRules.Dist(here, _visitCell)} cell from ({_visitCell.X},{_visitCell.Y}))");
            }
            entering = false;
        }
        if (entering && id != _visitArea)
        {
            // 8판 B3 976.5 / 9판 gd2 551.6: a step back into the area just left while walking in / standing for the answer is not a new visit
            int leftNow = _leaveAt >= 0f ? AITravel.AreaId(map.AreaAt(_leaveCell)) : 0;
            bounce = AITravelRules.BounceBack(_mode == Mode.Wander || _mode == Mode.Wait, id, leftNow, now - _leaveAt, AIAreaRules.Dist(here, _leaveCell));
            if (bounce) entering = false;
        }
        EntryDiag(map, here, id, entering, bounce, now);   // every tick: counts only a new step into an area (EntryDiagState)
        if (entering && id != _visitArea && _visitArea != 0) { _leaveCell = _visitCell; _leaveAt = now; }
        if (entering)
        {
            // travelpp-review-1 3: came in straight from a neighbouring area (a contact, no connector cell between): that area is the way in
            _lastOutside = AIAreaRules.LastOutsideOnEntry(map, _prevCell, _lastOutside, area.Index);
            CloseBranch($"공간 {id}로 이어짐", ExitOutcome.Passed);
            AITravel.NoteAreaVisit(id); _visitArea = id; _leftArea = false; _visitCell = here; _visitIds.Clear(); _visitIds.Add(id);
            bool askedAhead = _askedAhead == id && _askedArea == id; _askedAhead = 0;
            if (!askedAhead) Ask(area, here, "새 공간 출구 선택 필요");
            if (_reserved != null && _reservedToken == _askToken) return TakeReserved(server, player, now, map);
            BeginWander(server, player, now, area);
        }
        if (area != null && id == _visitArea) _visitCell = here;
        if (area != null && id == _visitArea) _visitAt = now;   // 실기 1 D1: when the body was last in the room of this visit
        // an exit chosen for the area of this visit (waiting, walking in, or changing the exit while crossing)
        if (_reserved != null && _reservedToken == _askToken && _askedArea == _visitArea && _mode != Mode.Follow)
            return TakeReserved(server, player, now, map);

        switch (_mode)
        {
            case Mode.Cross: return TickCross(server, player, now, map, here);
            case Mode.Follow: return TickFollow(server, player, now, map, area, here);
            case Mode.Wander:
            {
                var step = NavStep(server, player, now);
                if (_halted || _walk.Active) return step;
                if (++_wanderIndex < _wander.Count) { NavTo(server, player, now, _wander[_wanderIndex]); return NavStep(server, player, now); }
                _mode = Mode.Wait; goto case Mode.Wait;
            }
            case Mode.Wait:
                // standing for the answer: the question stays the pending observation (re-observed every ExecutionReviewSeconds, AISkill)
                if (_askKey != null && _askedArea == _visitArea) ObserveOnce(_askKey, _askReason, lowerOnly: true);
                return BodyInput.Idle;
        }
        return BodyInput.Idle;
    }
    private BodyInput TickCross(World server, Entity player, float now, AIAreaRules.Map map, AITravelRules.Cell here)
    {
        var visit = AITravel.AreaById(map, _visitArea);
        bool side = _crossing.Kind == AIAreaRules.ExitKind.Frontier;
        // the analysis changed while crossing: follow a moved gate; a chosen passage that is gone stops the run (design 2.3)
        if (map != _crossMap && visit != null)
        {
            _crossMap = map;
            if (side)
            {
                // 최종 검수 G2: the chosen unseen side keeps its bearing (the wedge from the fixed origin); when that wedge has
                // no unknown edge left, only its one passage goes on (SidePassages), else stop and ask
                if (!FrontierTarget(visit, _crossing, here, null, out var cell, out _)) return SideSeen(server, player, now, map, visit, here);
                if (!cell.Equals(_crossing.Gate)) { _crossing.Gate = cell; NavTo(server, player, now, cell); }
            }
            else
            {
                var e = Resolve(visit, _crossing);
                // 막힘 말 나누기 (사용자 결정 2026-11-15, gpt막힘조사 ③): the map was analysed anew while crossing and the chosen exit
                // is not found in it again (Resolve) — no wall or collision was read; its own words and kind (MoveHalt.Relost), not 'blocked'
                if (e == null)
                    return Halt(server, MoveHalt.Relost, AITravelRules.RelostHalt, "gone:" + _crossing.Gate, AITravelRules.RelostReason);
                if (!e.Has(_crossing.Gate)) { _crossing = ChoiceOf(e, _crossing.Origin); NavTo(server, player, now, e.Gate); }
            }
        }
        var step = NavStep(server, player, now);
        if (_halted || _walk.Active) return step;
        // arrived at the gate
        var conn = map?.ConnectorAt(here);
        if (conn != null)
        {
            var entry = AIAreaRules.CrossEntry(conn, here, _prevCell, visit == null ? -1 : visit.Index);   // 가방상자 실기5 검수 E
            BeginFollow(entry, here);
            return TickFollow(server, player, now, map, null, here);
        }
        if (side && visit != null)
        {
            // 최종 검수 G2/S2: at an edge cell of the chosen side, go on to its next edge cell in the same wedge once the view
            // has shown something new; nothing left in the wedge = that side seen (no 'any exit within 3 cells' shortcut)
            if (!FrontierTarget(visit, _crossing, here, here, out var cell, out _)) return SideSeen(server, player, now, map, visit, here);
            if (map != _crossArrivalMap) { _crossArrivalMap = map; _edgeSince = -1f; _crossing.Gate = cell; NavTo(server, player, now, cell); return NavStep(server, player, now); }
            if (_edgeSince < 0) _edgeSince = now;
            if (now - _edgeSince < EdgeWaitSeconds) return BodyInput.Idle;
            return Halt(server, MoveHalt.DarkEdge, AITravelRules.DarkHalt, "dark:" + here, "고른 못 본 쪽 끝에서 더 보이지 않아 대기 중. 공간의 다른 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
        }
        return Halt(server, MoveHalt.ArrivedNothing, ExitOutcomes.OutcomeWord(MoveHalt.ArrivedNothing), "gone:" + here, "고른 출구에 도착했지만 이어지는 통로·공간이 보이지 않음. 다른 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
    }
    // The chosen unseen side has no unknown edge left in its wedge: its one passage is the way on (user-approved), none
    // or several = stop and ask.
    private BodyInput SideSeen(World server, Entity player, float now, AIAreaRules.Map map, AIAreaRules.Area visit, AITravelRules.Cell here)
    {
        var passages = SidePassages(map, visit, _crossing);
        if (passages.Count == 1) { _crossing = ChoiceOf(passages[0], _crossing.Origin); NavTo(server, player, now, passages[0].Gate); return NavStep(server, player, now); }
        // 막힘 말 나누기 (사용자 결정 2026-11-15): the outcome was '고른 쪽 끝이 막힘' for none and for several passages alike
        var sideHalt = passages.Count == 0 ? MoveHalt.SideNone : MoveHalt.SideMany;
        return Halt(server, sideHalt, ExitOutcomes.OutcomeWord(sideHalt), "seen:" + here, "고른 못 본 쪽이 다 보였고 그쪽으로 이어지는 통로가 " + (passages.Count == 0 ? "없음" : "여럿임") + ". 공간의 다른 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
    }
    private AIAreaRules.Map _crossArrivalMap;
    private BodyInput TickFollow(World server, Entity player, float now, AIAreaRules.Map map, AIAreaRules.Area area, AITravelRules.Cell here)
    {
        // the first step leads straight into an area (a corridor start at its mouth): walk in, the entry asks
        if (map != null && AITravelRules.StepIntoArea(map.AreaIndex(_firstCell) >= 0, map.ConnectorAt(here) != null, here.Equals(_entry), _leftArea, _forkStep, _walk.Active))   // 가방상자 실기5 고칠 것 1
        { _forkStep = true; NavTo(server, player, now, _firstCell); return NavStep(server, player, now); }
        var conn = map?.ConnectorAt(here) ?? map?.ConnectorAt(_firstCell);
        if (conn == null)
        {
            if (_walk.Active) return NavStep(server, player, now);   // a cell the analysis does not hold yet: keep the last way
            return Halt(server, MoveHalt.Lost, AITravelRules.LostHalt, "lost:" + here, "지금 자리가 본 통로·공간으로 확인되지 않아 대기 중. 다른 수단은 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
        }
        if (!conn.Cells.Contains(_firstCell) && conn.Cells.Contains(here)) { _entry = _prevCell; _firstCell = here; }   // the connector was relabelled
        var f = AIAreaRules.FollowOn(map, conn, _entry, _firstCell);
        switch (f.Kind)
        {
            case AIAreaRules.FollowKind.Way:
                if (f.ToArea >= 0)
                {
                    // the next area is in the observed map: ask its exits now so the answer can come before arrival
                    var next = map.Areas[f.ToArea]; int nid = AITravel.AreaId(next);
                    if (nid != 0 && _askedAhead != nid) { Ask(next, f.Target, "다음 공간 출구 선택 필요"); _askedAhead = nid; }
                }
                if (f.Target.Equals(here))
                {
                    if (_edgeSince < 0) _edgeSince = now;
                    if (now - _edgeSince < EdgeWaitSeconds) return BodyInput.Idle;
                    return Halt(server, MoveHalt.DarkWay, AITravelRules.DarkHalt, "dark:" + here, "통로 앞이 보이지 않아(본 칸 끝) 대기 중. 원래 목적 유지. 다른 수단은 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
                }
                _edgeSince = -1f;
                if (_alongMap != map || !_alongFrom.Equals(here) || !_alongTo.Equals(f.Target)) { _along = AIAreaRules.PathAlong(conn, here, f.Target); _alongMap = map; _alongFrom = here; _alongTo = f.Target; }
                var along = _along;
                var waypoint = along.Count == 0 ? f.Target : along[Math.Min(AIAreaRules.FollowLead, along.Count) - 1];
                if (!_walk.HoldsDoor && (!_walk.Active || !along.Contains(_navTarget) || AIAreaRules.Dist(here, _navTarget) <= 1)) NavTo(server, player, now, waypoint);
                return NavStep(server, player, now);
            case AIAreaRules.FollowKind.Fork:
                // 가방상자 실기4 결함 1 (placefull (-32,29): '남쪽 통로로 다시 출발' halted here 49 times, 0 cells each): a start from
                // the fork's own cell first steps into the chosen first cell, then the fork is said from there
                if (AITravelRules.StepInBeforeFork(here.Equals(_entry), here.Equals(_firstCell)) && (!_forkStep || _walk.Active)) { _forkStep = true; NavTo(server, player, now, _firstCell); return NavStep(server, player, now); }
                return Halt(server, MoveHalt.Fork, ExitOutcomes.OutcomeWord(MoveHalt.Fork), "fork:" + here, "통로가 여러 갈래로 보임. 갈래는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.");
            case AIAreaRules.FollowKind.Loop:
                return Halt(server, MoveHalt.Loop, AITravelRules.LoopHalt, "cycle:" + here, "보이는 통로가 고리로 이어져 새 끝이 없음(순환). 실행은 대기 중. 새 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.", null, conn);
            default:
                return Halt(server, MoveHalt.DeadEnd, AITravelRules.DeadEndHalt, "end:" + here, "보이는 통로 끝 또는 막힘에서 대기 중. 원래 목적 유지. 되돌아가기·다른 수단은 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.", null, conn);
        }
    }
    public override string Progress(World server, Entity player)
        => !_started ? "통로 탐색 준비" : _halted ? "멈춰서 다음 행동 선택을 기다림" : _mode == Mode.Cross ? "고른 출구로 공간을 건너는 중" : _mode == Mode.Follow ? "통로를 따라 걷는 중, 다음 공간에서 출구를 고름"
            : _mode == Mode.Wander ? "출구 답을 기다리며 공간 안쪽으로 걷는 중" : "출구 선택을 기다림. 서 있음. 출구 후보 또는 다른 행동을 선택해야 이동함.";
    public override void Cleanup(World server)
    {
        var s = _entryDiag.Flush(); if (s != null) AIPlayerSpikeMod.Log("TRAVEL-ENTER " + s + " (run end)");
        CloseBranch("결과 전에 다른 행동으로 바꿈", ExitOutcome.Aborted, true); _walk.Stop();
        AITravel.SaveAtMoveEnd();   // 2차 검수 반영: the skill ended (done, failed, cancelled) — when something changed since the stop's save
    }
    // area entry diagnostics (8판 B3 / 9판 gd2, EntryDiagState: only a new step into an area counts): a new visit's line when the
    // pair changes, and the first bounce of a visit in full — the area left and entered, the cell, the mode, where the walk
    // was going and the areas its planned tiles lie in.
    private void EntryDiag(AIAreaRules.Map map, AITravelRules.Cell here, int id, bool newVisit, bool bounce, float now)
    {
        var say = _entryDiag.Tick(id, _visitArea, newVisit, bounce, now, out var summary);
        if (summary != null) AIPlayerSpikeMod.Log("TRAVEL-ENTER " + summary);
        if (say == AITravelRules.EntryDiagState.Say.None) return;
        string runs = "none";
        var path = _walk.Active ? _walk.PathTiles : null;
        if (path != null && map != null)
        {
            var ids = new List<int>(path.Count);
            foreach (var t in path) { var c = AITravel.Cell(t); var a = map.AreaAt(c); ids.Add(a != null ? AITravel.AreaId(a) : 0); }
            runs = AITravelRules.AreaRuns(ids);
        }
        string to = _walk.Active ? $"({_navTarget.X},{_navTarget.Y})" : "-";
        AIPlayerSpikeMod.Log($"TRAVEL-ENTER {_visitArea}->{id} at ({here.X},{here.Y}) mode={_mode} walk-to={to} path-areas=[{runs}]" +
            (bounce ? $" bounce-ignored (left {now - _leaveAt:F1}s ago, {AIAreaRules.Dist(here, _leaveCell)} cell from ({_leaveCell.X},{_leaveCell.Y}))" : ""));
    }
}
