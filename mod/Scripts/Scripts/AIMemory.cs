// AIExplore — exploration memory and "dig toward" (tunnelling) for the AI body.
// Design: work/2026-11/2026-11-03-파들어가기-탐색기억.md (session 코어키퍼-AI-캐릭터).
//
// - AIMemory: per world, remembered ore walls, crafting stations, rare finds, no-damage hits, and per-character world memory.
//   Persisted next to the per-world AI character:
//   <persistentDataPath>/AIPlayers/<world ServerGuid>/<member id>/memory.json (per character). Remembered ores are offered to the decision layer
//   only as "remembered (last seen T ago)" — never as live observations. A remembered ore is forgotten when the AI
//   sees that tile again without the ore.
// - AITunnel.Plan: cheapest route from the AI to a target through walkable tiles and diggable walls (Dijkstra; a wall
//   costs by estimated hits = ceil(hp / (damage - reduction))). Only tiles the AI can see now or has seen before are
//   used; walls the estimated damage can't hurt are avoided and counted as "도구 부족".
// - TunnelSkill: alternates mining the next wall on the planned route (MineSkill) and walking (AIFastWalkRunner), replanning
//   after every step, with observed progress/fail facts.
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

public static class AIMemory
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed class State
    {
        public readonly Dictionary<int2, Station> _stations = new Dictionary<int2, Station>();
        public readonly Dictionary<(int id, int2 t), long> _noDamage = new Dictionary<(int, int2), long>();
        public readonly Dictionary<int2, LockedWarpMem> _warps = new Dictionary<int2, LockedWarpMem>();
        public readonly List<BossMem> _bosses = new List<BossMem>();
        public string _world;
        public string _path;
        public readonly Dictionary<int2, Ore> _ores = new Dictionary<int2, Ore>();
        public int _oreGoneVer = -1;
        public bool _dirty;
        public bool _cattlePurged;
        public readonly List<(int2 tile, ObjectID id)> _cattlePurgedPendingSql = new List<(int2, ObjectID)>();
        public float _lastObserve = -999f;
        public float _lastSave;
        // 희귀 자연 채집물 (Core/AIRareFinds.cs): the finds (a memory field) and the book that keeps them (this scan's sightings,
        // whether the file has the arrays), the last scan time
        public readonly Dictionary<(int id, int2 tile), AIRareFindBook.Find> _finds = new Dictionary<(int id, int2 tile), AIRareFindBook.Find>();
        public readonly AIRareFindBook _findBook;
        public float _lastFindScan = -999f;
        public State() { _findBook = new AIRareFindBook(_finds); }
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Memory);
    private static State S => StateOf(AIAgent.Cur);
    internal static string WorldOfPeek(AIAgent a) => a.Peek<State>(AISlot.Memory)?._world;   // The world a member's memory was loaded for, without creating a slot.

    [Serializable]
    public class Data
    {
        public int version = 1;
        // remembered ores as parallel primitive arrays (JsonUtility drops nested custom classes in mod-compiled code)
        public int[] oreXY = new int[0];     // x0,y0,x1,y1,...
        public int[] oreId = new int[0];
        public int[] oreTs = new int[0];
        public long[] oreSeen = new long[0];
        // mining bonus last seen while holding each tool (so tunnel plans know it before the tool is held again)
        public int[] toolId = new int[0];
        public int[] toolBonus = new int[0];
        // learned combat numbers (AIVitals.ExportLearned)
        public int[] combatLearned = new int[0];
        // crafting stations the AI has seen or placed (entity tile), with the time last seen and whether it placed it
        public int[] stationId = new int[0];
        public int[] stationXY = new int[0];
        public long[] stationSeen = new long[0];
        public int[] stationPlaced = new int[0];
        // learned drops (AIDrops.Export): flat records [source, item, times, total, breaks]
        public int[] drops = new int[0];
        // objects that took no damage when hit (BreakSkill): object id, entity tile, when
        public int[] noDmgId = new int[0];
        public int[] noDmgXY = new int[0];
        public long[] noDmgSeen = new long[0];
        // base and chests (AIBase.Export / Import): base tile, chests seen or placed, what was inside when last opened
        public int baseSet;
        public int[] baseXY = new int[0];
        public string baseBy = "";
        public long baseSeen;
        public int[] chestId = new int[0];
        public int[] chestXY = new int[0];
        public long[] chestSeen = new long[0];
        public int[] chestPlaced = new int[0];
        public long[] chestOpened = new long[0];
        public int[] chestSlots = new int[0];   // slots, free per chest
        public int[] chestItems = new int[0];   // flat [chest index, item, amount]
        // known water tiles (AIFarm.Export / Import); farmXY · farmSince stay in older files and are not read (the field: AIFarmPlotBook)
        public int[] farmXY = new int[0];
        public long[] farmSince = new long[0];
        public int[] waterXY = new int[0];
        public long[] waterSeen = new long[0];
        // known cooking pots (AICook.Export / Import, 먹거리 자급 3; every pot seen) and, beside each, what this
        // character put in (its two inputs, the dish, when; 0 unix: nothing of mine)
        public int[] potId = new int[0];
        public int[] potXY = new int[0];
        public long[] potSeen = new long[0];
        public int[] potPutA = new int[0], potPutVarA = new int[0], potPutB = new int[0], potPutVarB = new int[0], potPutDish = new int[0], potPutDishVar = new int[0];
        public long[] potPutUnix = new long[0];
        public long[] potPutBatch = new long[0];
        public int[] potHeard = new int[0];   // 1: known from the board only (not seen by this character yet)
        // what this character put into auto processing stations (AISmelt.Export / Import, 2026-11-08 자동 가공; shared base
        // 2026-11-09: it limits nothing, smelt_ready and the report words): per station [key, output, input] and
        // [per, seconds*10, expected, put unix, ready unix] (the 2026-11-08 layout of 7 numbers is still read)
        public string[] smeltText = new string[0];
        public long[] smeltNum = new long[0];
        // 공용 용광로 순서 (2026-11-19 design.md v5 8장): this character's lines of the shared furnace order book and its deferred
        // holds (SmeltOrderBook.Export); smeltOrderSaved 0: a save from before the book (the lines are made again from smeltText)
        public string[] smeltOrderText = new string[0];
        public long[] smeltOrderNum = new long[0];
        public int smeltOrderSaved;
        // the base edge (AIEdge.Export / Import, 코어-안전지대 단계 2): plan (seed, inside tiles, gap tiles as
        // [gap, x, y], door tile) and what was placed for it ([item, x, y]) — the reference for repairs (단계 3)
        public int edgeSet;
        public int[] edgeSeed = new int[0];
        public int[] edgeIn = new int[0];
        public int[] edgePlan = new int[0];
        public int[] edgeDoorAt = new int[0];
        public int edgeDoorAxis;   // 0: unknown, 1: east-west side walls, 2: north-south side walls
        public int[] edgeWalls = new int[0];
        public int[] edgeDoors = new int[0];
        public int[] edgeLights = new int[0];
        public int[] edgeWiden = new int[0];   // 기지 넓히기 1차 X8 (review-impl1 꼭1): the widen's door places on the edge's gaps (x, y pairs)
        public int edgeWidenMoved;   // 기지 넓히기 1차 X22 (review-impl3 꼭D): 1 once the X1 ~ X7 move (AIEdge.WidenMigrate) was done on this file — never again
        public int[] edgeMyDoors = new int[0];   // 제작대-놓기 §6: [x, y] doors the AI placed off the edge plan (AIEdge my doors)
        public int[] edgeSeen = new int[0];   // 재검수 R3: [x, y, open 0/1] the last look of each edge tile (EdgeLastSeen)
        // remembered live bosses (ObjectID, tile [x, y], last seen unix)
        public int[] bossId = new int[0];
        public int[] bossXY = new int[0];
        public long[] bossSeen = new long[0];
        public int[] warpId = new int[0];
        public int[] warpXY = new int[0];
        public long[] warpSeen = new long[0];
        // 희귀 자연 채집물 (Core/AIRareFinds.cs, 2026-11-23): where this character saw rare natural gatherables — ObjectID, base tile
        // [x, y], size [w, h] (from the game's object info), first and last seen (unix). The LAST fields: a file that never had a
        // find is written without them (AIRareFinds.StripEmptyTail), byte for byte as before. Add no field after them (core-tests RF10).
        public int[] findId = new int[0];
        public int[] findXY = new int[0];
        public int[] findWH = new int[0];
        public long[] findFirst = new long[0];
        public long[] findSeen = new long[0];
    }

    public struct Ore { public ObjectID ore; public int tileset; public long seenUnix; }
    internal sealed class LockedWarpMem
    {
        internal ObjectID id;
        internal int2 tile;
        internal long seenUnix;
        internal int goneSeen;
        internal string Key => AIPlaces.ObjectId("warp", id.ToString(), tile.x, tile.y);
        internal BoardWarp Share(string me) => new BoardWarp { Key = Key, Id = id.ToString(), X = tile.x, Y = tile.y, SeenBy = me, SeenMs = seenUnix * 1000 };
    }

    internal static IEnumerable<LockedWarpMem> AllLockedWarps() => S._warps.Values;

    internal static long WarpSeen(string key, int2 tile)
    {
        Ensure();
        long seen = AIShare.Board.Warps.TryGetValue(key, out var shared) ? shared.SeenMs / 1000 : 0;
        if (S._warps.TryGetValue(tile, out var w) && w.Key == key && !AIShare.Board.IsGoneAfter(key, w.seenUnix * 1000))
            seen = Math.Max(seen, w.seenUnix);
        return seen;
    }

    internal static void PruneActivatedWarps(World server)
    {
        if (server == null || !server.IsCreated || !Ensure()) return;
        long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var w in AIWarpWorld.Snapshot(server))
            if (w.Point.State == WarpStateKind.Active) AIShare.Board.MarkGone(w.Key, ms);
        List<int2> gone = null;
        foreach (var w in S._warps.Values)
            if (AIShare.Board.IsGoneAfter(w.Key, w.seenUnix * 1000)) (gone ??= new List<int2>()).Add(w.tile);
        if (gone == null) return;
        foreach (var tile in gone) S._warps.Remove(tile);
        _dirty = true;
    }

    private static void NoteLockedWarp(ObjectID id, int2 tile, long unix)
    {
        if (!S._warps.TryGetValue(tile, out var w) || w.id != id)
        {
            S._warps[tile] = w = new LockedWarpMem { id = id, tile = tile };
            _dirty = true;
        }
        if (unix - w.seenUnix >= 30) _dirty = true;
        w.seenUnix = unix;
        w.goneSeen = 0;
        AIShare.Board.PutWarp(w.Share(AIAgent.Cur.Name));
    }

    private static void ObserveWarps(World server, float3 pos, long unix)
    {
        PruneActivatedWarps(server);
        foreach (var w in AIWarpWorld.Snapshot(server))
            if (w.Point.State != WarpStateKind.Active && AIVision.CanSee(pos, w.Tile)) NoteLockedWarp(w.Id, w.Tile, unix);
        List<int2> gone = null;
        foreach (var w in S._warps.Values)
        {
            if (!AIVision.CanSee(pos, w.tile) || AIWarpWorld.Find(server, w.tile, out var live) && live.Id == w.id) continue;
            if (++w.goneSeen < 2) continue;
            AIShare.Board.MarkGone(w.Key, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            (gone ??= new List<int2>()).Add(w.tile);
        }
        if (gone == null) return;
        foreach (var tile in gone) S._warps.Remove(tile);
        _dirty = true;
    }

    public struct BossMem { public ObjectID id; public int2 tile; public long seenUnix; public int goneSeen; }
    private static List<BossMem> _bosses => S._bosses;

    // A crafting station the AI saw (or placed). Key = the entity's tile. Out of view it is offered only as
    // "known station at X, last seen T"; it is forgotten when the AI sees that spot without it.
    public struct Station { public ObjectID id; public int2 tile; public long seenUnix; public bool placed; public int goneSeen; }
    private static Dictionary<int2, Station> _stations => S._stations;
    public static int StationCount => _stations.Count;
    // objects that did not take damage (id + tile -> unix time), across joins; shown as a fact, not a ban
    private static Dictionary<(int id, int2 t), long> _noDamage => S._noDamage;

    private static string _world { get => S._world; set => S._world = value; }
    private static string _path { get => S._path; set => S._path = value; }
    private static Dictionary<int2, Ore> _ores => S._ores;
    private static bool _dirty { get => S._dirty; set => S._dirty = value; }
    private static float _lastObserve { get => S._lastObserve; set => S._lastObserve = value; }
    private static float _lastSave { get => S._lastSave; set => S._lastSave = value; }
    public static int OreCount => _ores.Count;

    // Per character (multi-AI decision 2026-11-04: each character remembers only what it saw itself, like a person):
    // <persistentDataPath>/AIPlayers/<world>/<member id>/ holds memory.json and deaths.log.
    // goals.check 대기 5.1 (2026-11-15): the folder is made once per (world, member) and its path kept; later calls are the
    // string alone (it made the folder at every call: the report's RecentDowns and every enemy note's DownsNear touched the
    // disk on the main thread). The record writer makes a missing folder itself (AIRecordWriter.WithDir); the few files
    // written on the main thread make theirs before the write (make: AIEdge basemap, AIExpedition.SaveValuable,
    // AIPlanner.SaveAvoid), and the world's memory load makes it again (Ensure).
    private static readonly Dictionary<(string world, string member), string> _charDirs = new Dictionary<(string, string), string>();
    public static string CharDir(string worldId, bool make = false)
    {
        string member = AIAgent.Cur.Id;
        if (!make && _charDirs.TryGetValue((worldId ?? "", member), out string known)) return known;
        string d = Path.Combine(Application.persistentDataPath, "AIPlayers", worldId ?? "", member);
        try { Directory.CreateDirectory(d); _charDirs[(worldId ?? "", member)] = d; } catch { }   // kept only once it is made
        return d;
    }

    // Before per-character memory there was one AIPlayers/<world>/memory.json (and deaths.log); it was Claude's. Claude
    // starts from a copy of it the first time; the old files are left where they were.
    private static void MigrateLegacy(string w)
    {
        if (AIAgent.Cur.Id != "claude") return;
        string root = Path.Combine(Application.persistentDataPath, "AIPlayers", w);
        foreach (var f in new[] { "memory.json", "deaths.log" })
        {
            string from = Path.Combine(root, f), to = Path.Combine(CharDir(w), f);
            if (File.Exists(from) && !File.Exists(to))
            {
                File.Copy(from, to);
                AIPlayerSpikeMod.Log($"MEMORY: copied the single-AI {f} to Claude's own folder ({to}); the old file is kept");
            }
        }
    }

    private static bool Ensure()
    {
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return false;
        if (w == _world) return true;
        if (_world != null) Save(true);
        _world = w;
        _ores.Clear(); S._oreGoneVer = -1; _stations.Clear(); _noDamage.Clear(); _bosses.Clear(); S._warps.Clear(); S._findBook.Clear(); S._cattlePurged = false; S._cattlePurgedPendingSql.Clear(); AIDrops.Clear(); AIObjects.ClearMemory(); AIWalkStep.ClearFailedDoorCache(); AIWalkStep.ResetRecentStuckEdgesForMember(w, AIAgent.Cur?.Id); AIBlastWatch.Clear(); AIDetonateRules.UnlitWorld(w); AIBase.ClearMemory(); AIFarm.ClearMemory(); AICook.ClearMemory(); AISmelt.ClearMemory(); AIEdge.ClearWorld(); _dirty = false;   // Clears per-world memory and edge/door state on world change.
        _path = Path.Combine(CharDir(w, true), "memory.json");
        try
        {
            MigrateLegacy(w);
            AIRecords.WaitPath(_path, "memory.json load");   // 기록쓰기분리 condition 3: a save of this world still queued (left and joined again)
            if (File.Exists(_path))
            {
                string text = File.ReadAllText(_path, Encoding.UTF8);
                var d = JsonUtility.FromJson<Data>(text);
                if (d != null)
                {
                    for (int i = 0; d.toolId != null && d.toolBonus != null && i < d.toolId.Length && i < d.toolBonus.Length; i++)
                        if (!AITunnel.ToolBonus.ContainsKey((ObjectID)d.toolId[i])) AITunnel.ToolBonus[(ObjectID)d.toolId[i]] = d.toolBonus[i];
                    AIVitals.ImportLearned(d.combatLearned);
                    for (int i = 0; d.oreXY != null && d.oreId != null && d.oreTs != null && d.oreSeen != null && i < d.oreId.Length && 2 * i + 1 < d.oreXY.Length && i < d.oreTs.Length && i < d.oreSeen.Length; i++)
                        _ores[new int2(d.oreXY[2 * i], d.oreXY[2 * i + 1])] = new Ore { ore = (ObjectID)d.oreId[i], tileset = d.oreTs[i], seenUnix = d.oreSeen[i] };
                    for (int i = 0; d.stationId != null && d.stationXY != null && d.stationSeen != null && i < d.stationId.Length && 2 * i + 1 < d.stationXY.Length && i < d.stationSeen.Length; i++)
                    {
                        var t = new int2(d.stationXY[2 * i], d.stationXY[2 * i + 1]);
                        _stations[t] = new Station { id = (ObjectID)d.stationId[i], tile = t, seenUnix = d.stationSeen[i], placed = d.stationPlaced != null && i < d.stationPlaced.Length && d.stationPlaced[i] != 0 };
                    }
                    AIDrops.Import(d.drops);
                    for (int i = 0; d.noDmgId != null && d.noDmgXY != null && d.noDmgSeen != null && i < d.noDmgId.Length && 2 * i + 1 < d.noDmgXY.Length && i < d.noDmgSeen.Length; i++)
                        _noDamage[(d.noDmgId[i], new int2(d.noDmgXY[2 * i], d.noDmgXY[2 * i + 1]))] = d.noDmgSeen[i];
                    for (int i = 0; i < (d.warpId?.Length ?? 0) && i < (d.warpSeen?.Length ?? 0) && 2 * i + 1 < (d.warpXY?.Length ?? 0); i++)
                    {
                        var tile = new int2(d.warpXY[2 * i], d.warpXY[2 * i + 1]);
                        S._warps[tile] = new LockedWarpMem { id = (ObjectID)d.warpId[i], tile = tile, seenUnix = d.warpSeen[i] };
                    }
                    foreach (var b in AIBossMemRules.SanitizeLoaded(d.bossId, d.bossXY, d.bossSeen, IsValidBossId))
                        _bosses.Add(new BossMem { id = (ObjectID)b.Id, tile = new int2(b.X, b.Y), seenUnix = b.SeenUnix });
                    AIBase.Import(d);
                    AIFarm.Import(d);
                    AICook.Import(d);
                    AISmelt.Import(d);
                    AIEdge.Import(d);
                    S._findBook.Import(d.findId, d.findXY, d.findWH, d.findFirst, d.findSeen, AIRareFinds.HasArrays(text));
                    PurgeCattleStationsOnce(TryServerWorld(), null);
                }
            }
            AIPlayerSpikeMod.Log($"MEMORY loaded for world {w}: remembered ores {_ores.Count}, stations {_stations.Count} [{StationsText()}], learned drops [{AIDrops.Summary()}], no-damage objects {_noDamage.Count}{(S._finds.Count > 0 ? $", rare finds {S._finds.Count} [{FindsText()}]" : "")} ({_path})");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"MEMORY: reading {_path} failed; starting empty", e); }
        AIVitals.LoadDowns(w);   // goals.check 대기 5.1: deaths.log into memory once here (after the legacy copy); reports and decisions read that
        return true;
    }

    // 기록쓰기분리 (2026-11-13): the snapshot and its JSON are made here (main thread: the game's state, JsonUtility); the
    // file is written by the record writer thread (tmp -> File.Replace: no moment without memory.json). The dirty flag
    // goes down with the snapshot (a later change marks it again). Timed as memory.save.
    public static void Save(bool force)
    {
        AIKnowledge.Save(force);   // known.json saves with memory.json on leave / world change
        if (_world == null || _path == null) return;
        if (_world == AIPlayerSpikeMod.WorldId) PruneActivatedWarps(TryServerWorld());
        PruneSharedGoneOresStandalone();
        if (!_dirty && !force) return;
        using (AIFrameProf.S("memory.save"))
        try
        {
            var d = new Data();
            var oxy = new List<int>(); var oid = new List<int>(); var ots = new List<int>(); var osn = new List<long>();
            foreach (var kv in _ores)
            {
                if (AITravel.MapWhy(kv.Key) == AIMapWhy.ImmuneWall) continue;
                oxy.Add(kv.Key.x); oxy.Add(kv.Key.y); oid.Add((int)kv.Value.ore); ots.Add(kv.Value.tileset); osn.Add(kv.Value.seenUnix);
            }
            var ti = new List<int>(); var tb = new List<int>();
            foreach (var kv in AITunnel.ToolBonus) { ti.Add((int)kv.Key); tb.Add(kv.Value); }
            d.toolId = ti.ToArray(); d.toolBonus = tb.ToArray();
            d.combatLearned = AIVitals.ExportLearned();
            var sid = new List<int>(); var sxy = new List<int>(); var ssn = new List<long>(); var spl = new List<int>();
            foreach (var kv in _stations) { sid.Add((int)kv.Value.id); sxy.Add(kv.Key.x); sxy.Add(kv.Key.y); ssn.Add(kv.Value.seenUnix); spl.Add(kv.Value.placed ? 1 : 0); }
            d.stationId = sid.ToArray(); d.stationXY = sxy.ToArray(); d.stationSeen = ssn.ToArray(); d.stationPlaced = spl.ToArray();
            d.drops = AIDrops.Export();
            var nid = new List<int>(); var nxy = new List<int>(); var nsn = new List<long>();
            foreach (var kv in _noDamage) { nid.Add(kv.Key.id); nxy.Add(kv.Key.t.x); nxy.Add(kv.Key.t.y); nsn.Add(kv.Value); }
            d.noDmgId = nid.ToArray(); d.noDmgXY = nxy.ToArray(); d.noDmgSeen = nsn.ToArray();
            AIBase.Export(d);
            AIFarm.Export(d);
            AICook.Export(d);
            AISmelt.Export(d);
            AIEdge.Export(d);
            d.oreXY = oxy.ToArray(); d.oreId = oid.ToArray(); d.oreTs = ots.ToArray(); d.oreSeen = osn.ToArray();
            var bid = new List<int>(_bosses.Count); var bxy = new List<int>(_bosses.Count * 2); var bsn = new List<long>(_bosses.Count);
            foreach (var b in _bosses) { bid.Add((int)b.id); bxy.Add(b.tile.x); bxy.Add(b.tile.y); bsn.Add(b.seenUnix); }
            d.bossId = bid.ToArray(); d.bossXY = bxy.ToArray(); d.bossSeen = bsn.ToArray();
            int nw = S._warps.Count, wi = 0;
            d.warpId = new int[nw]; d.warpXY = new int[nw * 2]; d.warpSeen = new long[nw];
            foreach (var w in S._warps.Values)
            {
                d.warpId[wi] = (int)w.id;
                d.warpXY[2 * wi] = w.tile.x; d.warpXY[2 * wi + 1] = w.tile.y;
                d.warpSeen[wi++] = w.seenUnix;
            }
            var finds = S._findBook;
            finds.Export(out d.findId, out d.findXY, out d.findWH, out d.findFirst, out d.findSeen);
            string json = JsonUtility.ToJson(d);
            if (!finds.Ever) json = AIRareFinds.StripEmptyTail(json);   // never a find: the file as it was before them
            _dirty = false;
            _lastSave = Time.realtimeSinceStartup;
            // the folder is made by the writer when missing; a write that fails for good marks this world's memory dirty again
            var st = S;
            AIRecords.Writer.Replace(_path, json, AIRecordWriter.Utf8, null, p => { if (st._path == p) st._dirty = true; });
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"MEMORY: saving {_path} failed", e); }
    }

    // Called every tick by the body executor; does work about once per second.
    // 3-지연.md: timed for the frame profiler (AIFrameProf)
    public static void Observe(World server, Entity player, float now, bool force = false)
    { using (AIFrameProf.S(force ? "memory.force" : "memory")) ObserveImpl(server, player, now, force); }
    private static void ObserveImpl(World server, Entity player, float now, bool force)
    {
        if (!force && now - _lastObserve < 1f) return;
        _lastObserve = now;
        if (!Ensure()) return;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return;
        if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0) return;
        float3 pos = em.GetComponentData<LocalTransform>(player).Position;
        float2 half = AIVision.HalfExtents();
        bool memSql = AIMemSql.On;   // 기억 통합 SQLite (on unless AIPlayers/memsql.off): this tick's chests and kinds go to the database as one batch
        if (memSql) AIMemSql.BeginObserve();
        var changes = memSql ? new AIMemoryChanges() : null;   // 기억 SQLite B4: what this tick changed (ores, stations, water, plots, known pots) for the database; null while memsql is off

        // ore walls in view: remember (with time); a remembered ore seen again without its ore is forgotten
        var tr = new AITileReader(server);
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var view = AIVision.ViewRect(pos, half);
        for (int x = view.X0; x <= view.X1; x++)
            for (int z = view.Y0; z <= view.Y1; z++)
            {
                var p = new int2(x, z);
                if (!tr.Loaded(p, out _)) continue;
                tr.Read(p, out var cell);
                if (cell.HasWall && cell.HasOre && !cell.HasImmune)
                {
                    int oreTs = cell.OreTileset;
                    AIBrain.TryOreObject(server, oreTs, out ObjectID obj);
                    if (obj != ObjectID.None && AIShare.Board.HasOreGone && AIShare.IsBoardWorld(_world))
                        AIShare.ClearOreGone(AIPlaces.ObjectId("ore", obj.ToString(), p.x, p.y));
                    bool known = _ores.TryGetValue(p, out var old);
                    if (!known || old.ore != obj || unix - old.seenUnix >= 30) _dirty = true;
                    if (changes != null) { if (!known || old.ore != obj) changes.Ores.Add((p, known ? (ObjectID?)old.ore : null, obj)); changes.OresSeen.Add((p, obj, oreTs)); }
                    _ores[p] = new Ore { ore = obj, tileset = oreTs, seenUnix = unix };
                    if (AISceneLog.On) AIWState.Note("AIMemory.State._ores", p, _ores[p]);   // S0 code review S10: no boxing while recording is off
                }
                else if (_ores.TryGetValue(p, out var gone))
                {
                    NoteSeenOreGone(server, p, gone.ore, cell.HasWall && cell.HasOre && cell.HasImmune, pos, changes);
                }
                else if (cell.HasWall && cell.HasOre && cell.HasImmune)
                {
                    AIBrain.TryOreObject(server, cell.OreTileset, out ObjectID immObj);
                    NoteSeenOreGone(server, p, immObj, true, pos, changes);
                }
            }
        PruneSharedGoneOres(changes);
        ObserveStations(server, player, pos, unix, changes);
        ObserveFinds(server, player, pos, unix, now, tr, changes);
        ObserveWarps(server, pos, unix);
        try { ObserveBosses(server, pos, unix); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: bosses in view failed", e); }
        try { AIBase.Observe(server, player, pos, unix); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: chests in view failed", e); }
        AIKnowledge.Note(server, player, now);   // seen/held for the knowledge graph (own file, own timer)
        try { AIFarm.Observe(server, player, pos, unix, changes); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: farm plots / water in view failed", e); }
        try { AICook.Observe(server, player, pos, unix, changes); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: cooking pots in view failed", e); }
        try { AISmelt.Observe(server, player, pos, unix); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: smelting stations in view failed", e); }
        if (memSql) { try { AIMemSql.Changes(server, changes, unix); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: tile / station changes failed", e); } }
        if (memSql) { try { AIMemSql.EndObserve(unix); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: observation batch failed", e); } }
        if (_dirty && now - _lastSave > 30f) Save(false);
    }

    internal static World TryServerWorld()
    {
        try
        {
            var server = Manager.ecs?.ServerWorld;
            return server != null && server.IsCreated ? server : null;
        }
        catch { return null; }
    }

    private static void FlushPendingCattlePurgeSql(AIMemoryChanges changes)
    {
        if (changes == null || S._cattlePurgedPendingSql.Count == 0) return;
        foreach (var (t, id) in S._cattlePurgedPendingSql) changes.PurgedStation(t, id);
        S._cattlePurgedPendingSql.Clear();
    }

    // Removes any previously persisted cattle entries from remembered stations once the server prefab database is ready,
    // notifying the shared board and queuing SQLite purge updates. Marks completion only when every station kind resolves.
    private static void PurgeCattleStationsOnce(World server, AIMemoryChanges changes)
    {
        FlushPendingCattlePurgeSql(changes);
        if (S._cattlePurged) return;
        if (server == null || !server.IsCreated || !AICook.IsDbReady(server)) return;
        var drop = new List<(int2 tile, Station st)>();
        bool allResolved = true;
        foreach (var kv in _stations)
        {
            if (!AICraft.TryIsCattlePrefab(server, kv.Value.id, out bool isCattle))
            {
                allResolved = false;
                continue;
            }
            if (isCattle) drop.Add((kv.Key, kv.Value));
        }
        foreach (var (t, st) in drop)
        {
            _stations.Remove(t);
            if (changes != null) changes.PurgedStation(t, st.id);
            else S._cattlePurgedPendingSql.Add((t, st.id));
            _dirty = true;
            AIShare.NoteGone(AIPlaces.ObjectId("station", st.id.ToString(), t.x, t.y));
            AIPlayerSpikeMod.Log($"MEMORY: station {st.id} at ({t.x},{t.y}) is cattle; purged from memory");
        }
        if (allResolved) S._cattlePurged = true;
    }

    // Crafting stations in view are remembered (kind, tile, time). A remembered station whose tile is in view while no
    // station of that kind is there, on two observations in a row (about 2 s; a station entity can appear a moment
    // after its area loads), is forgotten.
    private static void ObserveStations(World server, Entity player, float3 pos, long unix, AIMemoryChanges changes)
    {
        var inView = new Dictionary<int2, AICraft.Station>();
        try
        {
            foreach (var s in AICraft.StationsInView(server, player)) inView[AIBody.TileOf(s.pos)] = s;
            foreach (var s in AIPlaceGoal.PowerFacilitiesInView(server, player))
            {
                var t = AIBody.TileOf(s.pos);
                if (!inView.ContainsKey(t)) inView[t] = s;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: stations in view failed", e); return; }
        PurgeCattleStationsOnce(server, changes);
        foreach (var kv in inView)
        {
            bool had = _stations.TryGetValue(kv.Key, out var old);
            var seen = kv.Value;
            if (!had || old.id != seen.id)
            {
                AIPlayerSpikeMod.Log($"MEMORY: station {seen.id} seen at ({kv.Key.x},{kv.Key.y}){(had ? $" (was {old.id})" : "")}; remembered");
                old = new Station { id = seen.id, tile = kv.Key };
                _dirty = true;
            }
            if (unix - old.seenUnix >= 30) _dirty = true;
            old.seenUnix = unix; old.goneSeen = 0;
            _stations[kv.Key] = old;
            changes?.SawStation(kv.Key, seen.id, seen.entity);
        }
        foreach (var t in new List<int2>(_stations.Keys))
        {
            if (inView.ContainsKey(t) || !AIVision.CanSee(pos, t)) continue;
            var st = _stations[t];
            st.goneSeen++;
            if (st.goneSeen >= 2)
            {
                _stations.Remove(t);
                changes?.LostStation(t, st.id);
                _dirty = true;
                AIShare.NoteGone(AIPlaces.ObjectId("station", st.id.ToString(), t.x, t.y));   // 공용생활 (design.md 4-1): the board drops it too
                AIPlayerSpikeMod.Log($"MEMORY: station {st.id} at ({t.x},{t.y}) seen gone; forgotten (last seen {Ago(st.seenUnix)}{(st.placed ? ", placed by the AI" : "")})");
            }
            else _stations[t] = st;
        }
    }

    // The AI placed a station (PlaceSkill saw it next to itself).
    public static void NotePlaced(ObjectID id, float3 p)
    {
        if (!Ensure()) return;
        if (AICraft.IsCattlePrefab(TryServerWorld(), id)) return;
        int2 t = AIBody.TileOf(p);
        _stations[t] = new Station { id = id, tile = t, seenUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), placed = true };
        _dirty = true;
        AIPlayerSpikeMod.Log($"MEMORY: station {id} placed by the AI at ({t.x},{t.y}); remembered");
    }

    // Removes an ore confirmed missing or immune in view from local memory, SQLite, and the shared board.
    internal static void NoteSeenOreGone(World server, int2 p, ObjectID expectedOre, bool immune, float3 bodyPos, AIMemoryChanges batchChanges = null)
    {
        if (!Ensure()) return;
        bool had = _ores.TryGetValue(p, out var gone);
        if (had && expectedOre != ObjectID.None && gone.ore != expectedOre)
        {
            AIShare.NoteOreGone(AIPlaces.ObjectId("ore", expectedOre.ToString(), p.x, p.y), immune);
            return;
        }
        ObjectID shareId = had && gone.ore != ObjectID.None ? gone.ore : expectedOre;
        if (had)
        {
            _ores.Remove(p);
            _oreWords.Remove(p);
            if (AISceneLog.On) AIWState.Note("AIMemory.State._ores", p, null);
            _dirty = true;
            AIPlayerSpikeMod.Log($"MEMORY: ore at ({p.x},{p.y}) {(immune ? "seen immune" : "seen gone")}; forgotten (body {bodyPos.x:F2},{bodyPos.z:F2})");
            if (batchChanges != null) batchChanges.LostOre(p, gone.ore, immune);
            else if (AIMemSql.On) { var ch = new AIMemoryChanges(); ch.LostOre(p, gone.ore, immune); try { AIMemSql.Changes(server, ch, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: immediate ore gone failed", e); } }
        }
        else if (immune)
        {
            if (batchChanges != null) batchChanges.ImmuneOres.Add((p, shareId, false));
            else if (AIMemSql.On) { var ch = new AIMemoryChanges(); ch.ImmuneOres.Add((p, shareId, false)); try { AIMemSql.Changes(server, ch, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: immediate immune ore failed", e); } }
        }
        if (shareId != ObjectID.None)
            AIShare.NoteOreGone(AIPlaces.ObjectId("ore", shareId.ToString(), p.x, p.y), immune);
    }

    private static bool SqlAttachPending()
    {
        bool memSql = AIMemSql.On;
        if (memSql) return false; else return AIMemSql.PendingAttach;
    }

    private static void PruneSharedGoneOres(AIMemoryChanges changes)
    {
        if (!AIShare.IsBoardWorld(_world)) return;
        int ver = AIShare.Board.OreGoneVersion;
        if (S._oreGoneVer == ver) return;
        if (changes == null && SqlAttachPending()) return;
        S._oreGoneVer = ver;
        if (!AIShare.Board.HasOreGone || _ores.Count == 0) return;
        List<(int2 p, Ore o)> drop = null;
        foreach (var kv in _ores)
        {
            if (kv.Value.ore == ObjectID.None) continue;
            string key = AIPlaces.ObjectId("ore", kv.Value.ore.ToString(), kv.Key.x, kv.Key.y);
            if (!AIShare.IsOreGone(key, kv.Value.seenUnix)) continue;
            (drop ?? (drop = new List<(int2, Ore)>())).Add((kv.Key, kv.Value));
        }
        if (drop == null) return;
        foreach (var (p, o) in drop)
        {
            _ores.Remove(p);
            _oreWords.Remove(p);
            changes?.SharedGoneOres.Add((p, o.ore));
            if (AISceneLog.On) AIWState.Note("AIMemory.State._ores", p, null);
            _dirty = true;
            AIPlayerSpikeMod.Log($"MEMORY: ore {o.ore} at ({p.x},{p.y}) forgotten via teammate share");
        }
    }

    private static void PruneSharedGoneOresStandalone()
    {
        if (!AIShare.IsBoardWorld(_world)) return;
        if (S._oreGoneVer == AIShare.Board.OreGoneVersion) return;
        bool memSql = AIMemSql.On;
        if (!memSql && SqlAttachPending()) return;
        var ch = memSql ? new AIMemoryChanges() : null;
        PruneSharedGoneOres(ch);
        if (memSql && ch != null && ch.SharedGoneOres.Count > 0) { try { AIMemSql.Changes(TryServerWorld(), ch, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); } catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: shared gone ore flush on save failed", e); } }
    }

    private static bool IsOreSharedGone(int2 p, Ore o)
        => AIShare.IsBoardWorld(_world)
           && S._oreGoneVer != AIShare.Board.OreGoneVersion
           && AIShare.Board.HasOreGone
           && o.ore != ObjectID.None
           && AIShare.IsOreGone(AIPlaces.ObjectId("ore", o.ore.ToString(), p.x, p.y), o.seenUnix);

    public static bool WasOreSharedGone(int2 p, ObjectID want, out bool immune)
    {
        immune = false;
        if (want == ObjectID.None || !AIShare.Board.HasOreGone || !AIShare.IsBoardWorld(_world)) return false;
        string key = AIPlaces.ObjectId("ore", want.ToString(), p.x, p.y);
        if (!AIShare.Board.Gone.ContainsKey(key)) return false;
        immune = AIShare.IsOreImmuneGone(key);
        return true;
    }

    // 제작대-놓기 (places, AIPlaceGoal): every remembered station (in view too), one at a tile, and remembered ores
    public static List<Station> AllStations() { Ensure(); return new List<Station>(_stations.Values); }
    public static bool StationAt(int2 t, out Station s) { Ensure(); return _stations.TryGetValue(t, out s); }
    public static bool OreAt(int2 t, out Ore o)
    {
        Ensure();
        if (AITravel.MapWhy(t) == AIMapWhy.ImmuneWall) { o = default; return false; }
        if (!_ores.TryGetValue(t, out o) || IsOreSharedGone(t, o)) { o = default; return false; }
        return true;
    }
    /// <summary>Where an ore is remembered, not yet looked at one by one (OreAt).</summary>
    internal static List<int2> OreTiles() { Ensure(); return new List<int2>(_ores.Keys); }
    public static List<(int2 p, Ore o)> AllOres()
    {
        Ensure();
        var l = new List<(int2, Ore)>();
        foreach (var kv in _ores)
        {
            if (AITravel.MapWhy(kv.Key) == AIMapWhy.ImmuneWall || IsOreSharedGone(kv.Key, kv.Value)) continue;
            l.Add((kv.Key, kv.Value));
        }
        return l;
    }

    private static bool IsValidBossId(int rawId)
    {
        if (rawId == 0) return false;
        if (AICombatBoss.IsSupported(rawId)) return true;
        if (!Enum.IsDefined(typeof(ObjectID), rawId)) return false;
        var id = (ObjectID)rawId;
        try
        {
            bool worldReady = Manager.ecs != null
                && ((Manager.ecs.ClientWorld != null && Manager.ecs.ClientWorld.IsCreated)
                    || (Manager.ecs.ServerWorld != null && Manager.ecs.ServerWorld.IsCreated));
            if (worldReady)
                return PugDatabase.HasComponent<BossCD>(id);
        }
        catch { }
        return AICombatHandoff.IsBossName(id.ToString());
    }

    private static float3 ResolveBossMemoryPos(EntityManager em, Entity e, ObjectID bossId, float3 livePos)
    {
        if (AICombatBoss.IsMobileSingle((int)bossId)) return livePos;
        if (e != Entity.Null && em.Exists(e) && em.HasComponent<SpawnPointCD>(e))
        {
            float3 sp = em.GetComponentData<SpawnPointCD>(e).position;
            if (math.lengthsq(sp.xz) > 1e-4f && math.distance(sp.xz, livePos.xz) <= 60f)
                return sp;
        }
        return livePos;
    }

    private static void RememberBossInternal(ObjectID id, float3 pos, long unix)
    {
        if (!IsValidBossId((int)id)) return;
        int2 tile = AIBody.TileOf(pos);
        int bestIdx = -1;
        float bestDist = float.MaxValue;
        bool isMobileSingle = AICombatBoss.IsMobileSingle((int)id);
        for (int i = 0; i < _bosses.Count; i++)
        {
            if (_bosses[i].id != id) continue;
            float d = math.distance((float2)_bosses[i].tile, (float2)tile);
            if ((isMobileSingle || d <= AIBossMemRules.SameRadius) && d < bestDist) { bestDist = d; bestIdx = i; }
        }
        if (bestIdx >= 0)
        {
            var old = _bosses[bestIdx];
            if (unix < old.seenUnix) return;
            if (!math.all(old.tile == tile) || unix - old.seenUnix >= 30) _dirty = true;
            old.tile = tile; old.seenUnix = unix; old.goneSeen = 0;
            _bosses[bestIdx] = old;
        }
        else
        {
            _bosses.Add(new BossMem { id = id, tile = tile, seenUnix = unix, goneSeen = 0 });
            if (_bosses.Count > AIBossMemRules.MaxRemembered)
            {
                int oldestIdx = 0;
                for (int i = 1; i < _bosses.Count; i++)
                    if (_bosses[i].seenUnix < _bosses[oldestIdx].seenUnix) oldestIdx = i;
                _bosses.RemoveAt(oldestIdx);
            }
            _dirty = true;
            AIPlayerSpikeMod.Log($"MEMORY: boss {id} seen at ({tile.x},{tile.y}); remembered");
        }
    }

    private static void ObserveBosses(World server, float3 pos, long unix)
    {
        var alive = new List<(ObjectID id, int2 memTile, int2 liveTile)>();
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(
            ComponentType.ReadOnly<BossCD>(),
            ComponentType.ReadOnly<HealthCD>(),
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<ObjectDataCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        using (var hps = q.ToComponentDataArray<HealthCD>(Allocator.Temp))
        using (var trs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        using (var ods = q.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                if (hps[i].health <= 0) continue;
                var e = ents[i];
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                var id = ods[i].objectID;
                if (id == ObjectID.None) continue;
                float3 bp = trs[i].Position;
                float3 memPos = ResolveBossMemoryPos(em, e, id, bp);
                int2 memTile = AIBody.TileOf(memPos);
                int2 liveTile = AIBody.TileOf(bp);
                alive.Add((id, memTile, liveTile));
                if (!AIVision.CanSee(pos, bp.xz)) continue;
                RememberBossInternal(id, memPos, unix);
            }
        }
        if (AIBrain.InCombatNow) return;
        for (int i = _bosses.Count - 1; i >= 0; i--)
        {
            var b = _bosses[i];
            if (AICombatBoss.IsMobileSingle((int)b.id)) continue;
            bool stillAlive = false;
            for (int j = 0; j < alive.Count; j++)
            {
                if (alive[j].id != b.id) continue;
                if (math.distance((float2)alive[j].memTile, (float2)b.tile) <= AIBossMemRules.SameRadius
                    || math.distance((float2)alive[j].liveTile, (float2)b.tile) <= AIBossMemRules.SameRadius)
                { stillAlive = true; break; }
            }
            if (stillAlive) continue;
            if (!AIVision.CanSee(pos, (float2)b.tile) || math.distance(pos.xz, (float2)b.tile) > 10f) continue;
            b.goneSeen++;
            if (b.goneSeen >= 3)
            {
                _bosses.RemoveAt(i);
                _dirty = true;
                AIPlayerSpikeMod.Log($"MEMORY: boss {b.id} at ({b.tile.x},{b.tile.y}) seen gone; forgotten");
                AIExperience.BossAbsent(b.id, b.tile);
            }
            else _bosses[i] = b;
        }
    }

    public static void RememberBoss(ObjectID id, float3 pos)
    {
        if (id == ObjectID.None || !Ensure()) return;
        RememberBossInternal(id, pos, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public static void ForgetBossById(ObjectID bossId)
    {
        if (bossId == ObjectID.None || !Ensure()) return;
        bool removed = false;
        for (int i = _bosses.Count - 1; i >= 0; i--)
        {
            var b = _bosses[i];
            if (b.id != bossId) continue;
            _bosses.RemoveAt(i);
            removed = true;
            AIPlayerSpikeMod.Log($"MEMORY: boss {b.id} at ({b.tile.x},{b.tile.y}) forgotten");
        }
        if (removed) _dirty = true;
    }

    public static void ForgetBossNear(ObjectID id, int2 tile, int radius)
    {
        if (!Ensure()) return;
        bool removed = false;
        for (int i = _bosses.Count - 1; i >= 0; i--)
        {
            var b = _bosses[i];
            if (id == ObjectID.None && AICombatBoss.IsMobileSingle((int)b.id)) continue;
            if (id != ObjectID.None && b.id != id) continue;
            if (math.distance((float2)b.tile, (float2)tile) <= radius)
            {
                _bosses.RemoveAt(i);
                removed = true;
                AIPlayerSpikeMod.Log($"MEMORY: boss {b.id} at ({b.tile.x},{b.tile.y}) forgotten");
            }
        }
        if (removed) _dirty = true;
    }

    public static bool TryFindRememberedBoss(ObjectID id, float3 fromPos, out int2 tile)
    {
        tile = default;
        if (!Ensure()) return false;
        float bestDist = float.MaxValue;
        bool found = false;
        for (int i = 0; i < _bosses.Count; i++)
        {
            var b = _bosses[i];
            if (id != ObjectID.None ? b.id != id : !AICombatBoss.IsSupported((int)b.id)) continue;
            float d = math.distance(fromPos.xz, (float2)b.tile);
            if (d < bestDist) { bestDist = d; tile = b.tile; found = true; }
        }
        return found;
    }

    public static bool HasRememberedBossNear(ObjectID id, int2 tile, int radius)
    {
        if (!Ensure()) return false;
        for (int i = 0; i < _bosses.Count; i++)
        {
            var b = _bosses[i];
            if (id != ObjectID.None && b.id != id) continue;
            if (math.distance((float2)b.tile, (float2)tile) <= radius) return true;
        }
        return false;
    }

    public static List<BossMem> GetRememberedBosses()
    {
        Ensure();
        return new List<BossMem>(_bosses);
    }

    // 희귀 자연 채집물 (Core/AIRareFinds.cs; design work/2026-11/2026-11-23-희귀채집물/design.md 3.1-3.2): every
    // AIRareFinds.ScanEverySecs (every second observation tick), the objects of the target kinds in view are remembered at
    // their base tile (size, first and last seen); a remembered one whose footprint centre is in view while it is not there,
    // on two scans in a row, is forgotten (a station's rule). One copy of the object ids per scan; only a target kind reads
    // its entity, position, view, people-placed marks and object info. Timed as memory.finds; FindScan keeps the last
    // numbers for the measure (/ai mem).
    private static HashSet<int> _findIds;
    private static HashSet<int> FindIds()
    {
        // 첫채집 3-1: every sighting of a target goes to the planner's tell (a TellOnly one remembered for the first time, or owed
        // since it was dropped before told: 검수 중요 3); the hook is Core's so the tests' cut of ScanFinds runs without it
        if (AIRareFinds.Sighted == null) AIRareFinds.Sighted = (id, t, s, isNew) => AIPlanner.FindSeen((ObjectID)id, t, s, isNew);
        return _findIds ?? (_findIds = AIRareFinds.Ids(n => Enum.TryParse(n, out ObjectID o) ? (int?)(int)o : null));
    }
    private static readonly ComponentType[] FindQueryNone = { ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<TileCD>() };
    public struct FindScanNumbers { public int scans, objects, targets; public double lastMs, maxMs, totalMs; }
    public static FindScanNumbers FindScan;

    private static void ObserveFinds(World server, Entity player, float3 pos, long unix, float now, AITileReader tr, AIMemoryChanges changes)
    {
        var st = S;
        if (now - st._lastFindScan < AIRareFinds.ScanEverySecs - 0.5f) return;
        st._lastFindScan = now;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        using (AIFrameProf.S("memory.finds"))
        {
            try { ScanFinds(server, player, pos, unix, tr, changes, st._findBook); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("MEMORY: rare finds in view failed", e); }
        }
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        FindScan.scans++; FindScan.lastMs = ms; FindScan.totalMs += ms; if (ms > FindScan.maxMs) FindScan.maxMs = ms;
    }

    private static void ScanFinds(World server, Entity player, float3 pos, long unix, AITileReader tr, AIMemoryChanges changes, AIRareFindBook book)
    {
        var ids = FindIds();
        var em = server.EntityManager;
        book.BeginTick();
        int targets = 0, objects;
        using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() }, None = FindQueryNone }))
        using (var ods = q.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
        {
            objects = ods.Length;
            NativeArray<Entity> ents = default;
            try
            {
                for (int i = 0; i < ods.Length; i++)
                {
                    var od = ods[i];
                    if (!ids.Contains((int)od.objectID)) continue;
                    if (!ents.IsCreated) ents = q.ToEntityArray(Allocator.Temp);
                    var e = ents[i];
                    if (e == player) continue;
                    float3 p = em.GetComponentData<LocalTransform>(e).Position;
                    int2 et = AIBody.TileOf(p);
                    ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation);
                    int2 size = info != null ? AIRareFinds.Size(info.prefabTileSize.x, info.prefabTileSize.y) : new int2(1, 1);
                    int2 corner = info != null ? new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y) : int2.zero;
                    int2 bt = AIRareFinds.BaseTile(et, size, corner, info != null && info.centerIsAtEntityPosition);
                    // 검수 중요-1: seen when its view point (the footprint centre) is in view — the same point a miss is counted at
                    // (AIRareFindBook.Missed), so a find at the edge of the view is either seen or not looked at, never missed
                    if (!AIVision.CanSee(pos, AIRareFinds.ViewPoint(bt, size))) continue;
                    // natural only: the kinds are; an object people placed is passed over all the same (design 3.0)
                    bool crop = (em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e)) && AIFarm.IsDug(tr, et);
                    bool placed = AIDetonateRules.PlacedByPeople(em.HasBuffer<ContainedObjectsBuffer>(e) || em.HasBuffer<InventoryBuffer>(e), em.HasBuffer<CanCraftObjectsBuffer>(e),
                        em.HasComponent<DoorCD>(e) || em.HasComponent<GateCD>(e), false /* no target kind has a recipe (design 2) */, crop,
                        em.HasComponent<RootCD>(e) || em.HasComponent<DestructibleObjectCD>(e), em.HasComponent<CritterCD>(e));
                    if (!AIRareFinds.Natural(placed)) continue;
                    targets++;
                    if (book.Saw((int)od.objectID, bt, size, unix, out bool isNew)) _dirty = true;
                    changes?.FindsSeen.Add((bt, od.objectID, size));
                    if (isNew) AIPlayerSpikeMod.Log($"MEMORY: find {od.objectID} seen at ({bt.x},{bt.y}) {size.x}x{size.y}; remembered");
                    AIRareFinds.Sighted?.Invoke((int)od.objectID, bt, size, isNew);
                }
            }
            finally { if (ents.IsCreated) ents.Dispose(); }
        }
        foreach (var f in book.Missed(c => AIVision.CanSee(pos, c)))
        {
            _dirty = true;
            changes?.FindsGone.Add((f.Tile, (ObjectID)f.Id));
            AIPlayerSpikeMod.Log($"MEMORY: find {(ObjectID)f.Id} at ({f.Tile.x},{f.Tile.y}) seen gone; forgotten (last seen {Ago(f.Seen)})");
        }
        FindScan.objects = objects; FindScan.targets = targets;
    }

    public static int FindCount { get { Ensure(); return S._finds.Count; } }
    public static string FindsText()
    {
        var parts = new List<string>();
        foreach (var f in S._finds.Values) parts.Add($"{(ObjectID)f.Id} ({f.Tile.x},{f.Tile.y}) {f.Size.x}x{f.Size.y} {Ago(f.Seen)}에 봄");
        return string.Join("; ", parts);
    }
    // the measure hook (/ai mem): the scan's numbers (this play) and the remembered finds
    public static string FindsStatus()
        => $"rare finds {FindCount} [{FindsText()}]; scans {FindScan.scans}, last scan objects {FindScan.objects} targets {FindScan.targets} in {FindScan.lastMs:F3} ms, mean {(FindScan.scans > 0 ? FindScan.totalMs / FindScan.scans : 0):F3} ms, max {FindScan.maxMs:F3} ms";

    // Remembered stations not in view now, nearest first.
    public static List<Station> RememberedStations(float3 aiPos)
    {
        Ensure();
        var l = new List<Station>();
        foreach (var kv in _stations) if (!AIVision.CanSee(aiPos, kv.Key)) l.Add(kv.Value);
        l.Sort((a, b) => math.distance(aiPos.xz, (float2)a.tile).CompareTo(math.distance(aiPos.xz, (float2)b.tile)));
        return l;
    }

    public static string StationsText(float3? aiPos = null)
    {
        var parts = new List<string>();
        foreach (var kv in _stations)
            parts.Add($"{kv.Value.id} ({kv.Key.x},{kv.Key.y}){(aiPos.HasValue ? $" {math.distance(aiPos.Value.xz, (float2)kv.Key):F0}칸" : "")} {Ago(kv.Value.seenUnix)}에 봄");
        return string.Join("; ", parts);
    }

    public static void NoteNoDamage(ObjectID id, float3 p)
    {
        if (!Ensure()) return;
        _noDamage[((int)id, AIBody.TileOf(p))] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _dirty = true;
        if (AIMemSql.On) AIMemSql.NoDamage(id, AIBody.TileOf(p), _noDamage[((int)id, AIBody.TileOf(p))]);   // 기억 SQLite B11 (on unless AIPlayers/memsql.off): to the database too
    }

    // 기억 SQLite B11 (the attach snapshot, AIMemSql.MemorySnapshot): copies — reads only (memory loaded for this world)
    public static List<AIRareFindBook.Find> FindsNow() { Ensure(); return new List<AIRareFindBook.Find>(S._findBook.All); }
    public static bool FindsKept { get { Ensure(); return S._findBook.Ever; } }
    public static List<(int id, int2 t, long seen)> NoDamageNow() { Ensure(); var l = new List<(int, int2, long)>(); foreach (var kv in _noDamage) l.Add((kv.Key.id, kv.Key.t, kv.Value)); return l; }

    public static bool NoDamageAt(ObjectID id, float3 p, out long when) { Ensure(); return _noDamage.TryGetValue(((int)id, AIBody.TileOf(p)), out when); }

    // Remembered ores of a given object (None = any), nearest first, excluding tiles the AI can see right now or observed as immune walls.
    public static List<(int2 p, Ore o)> RememberedOres(float3 aiPos, ObjectID want, int max)
    {
        Ensure();
        var l = _oreOrder; l.Clear();
        foreach (var kv in _ores)
        {
            if (want != ObjectID.None && kv.Value.ore != want) continue;
            if (AITravel.MapWhy(kv.Key) == AIMapWhy.ImmuneWall || IsOreSharedGone(kv.Key, kv.Value)) continue;
            if (AIVision.CanSee(aiPos, kv.Key)) continue;
            l.Add((math.distance(aiPos.xz, (float2)kv.Key), kv.Key, kv.Value));
        }
        l.Sort(_nearerOre);
        int n = max <= 0 ? l.Count : Math.Min(max, l.Count);
        var r = new List<(int2, Ore)>(n);
        for (int i = 0; i < n; i++) r.Add((l[i].p, l[i].o));
        return r;
    }
    private static readonly List<(float d, int2 p, Ore o)> _oreOrder = new List<(float d, int2 p, Ore o)>();
    private static readonly Comparison<(float d, int2 p, Ore o)> _nearerOre = (a, b) => a.d.CompareTo(b.d);

    // The words a remembered ore's choice is written with, the same for every member and every build: made once for the tile and its ore,
    // let go when a member sees the ore gone.
    public sealed class OreWords
    {
        public ObjectID Ore;
        public string Key, Label, Target, Item;   // "dig:x,y", "기억한 광석 X (x,y)", "기억한 광석 X", "X"
    }
    private static readonly Dictionary<int2, OreWords> _oreWords = new Dictionary<int2, OreWords>();
    public static OreWords WordsOf(int2 p, ObjectID ore)
    {
        if (_oreWords.TryGetValue(p, out var w) && w.Ore == ore) return w;
        string item = ore.ToString();
        return _oreWords[p] = new OreWords { Ore = ore, Key = $"dig:{p.x},{p.y}", Item = item, Target = "기억한 광석 " + item, Label = $"기억한 광석 {item} ({p.x},{p.y})" };
    }
    internal static void ForgetWords() => _oreWords.Clear();   // with the world

    public static void MarkDirty() { _dirty = true; }
    public static void Load() { Ensure(); }

    public static int CountOres(ObjectID want)
    {
        Ensure();
        int n = 0;
        foreach (var kv in _ores)
        {
            if (AITravel.MapWhy(kv.Key) == AIMapWhy.ImmuneWall || IsOreSharedGone(kv.Key, kv.Value)) continue;
            if (want == ObjectID.None || kv.Value.ore == want) n++;
        }
        return n;
    }

    public static string Ago(long unix)
    {
        long s = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix;
        return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전";
    }

    public static string AgoShape(long unix)
    {
        long s = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix;
        return s < 60 ? "#초 전" : s < 3600 ? "#분 전" : "#시간 전";
    }

    public static string Summary()
    {
        Ensure();
        return AIReportWorld.MemorySummaryText(AITravel.ObservedCount, CountOres(ObjectID.None), _stations.Count);
    }

    // Captures memory counts in a single Ensure() pass for the report's memory field.
    internal static MemoryFacts CaptureReportCounts()
    {
        Ensure();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int unknownOres = 0, activeOres = 0;
        foreach (var kv in _ores)
        {
            if (AITravel.MapWhy(kv.Key) == AIMapWhy.ImmuneWall || IsOreSharedGone(kv.Key, kv.Value)) continue;
            activeOres++;
            if (kv.Value.ore == ObjectID.None) { unknownOres++; continue; }
            string id = kv.Value.ore.ToString();
            counts.TryGetValue(id, out int count);
            counts[id] = count + 1;
        }
        var facts = new MemoryFacts { Seen = AITravel.ObservedCount, Ores = activeOres, Stations = _stations.Count };
        foreach (var pair in counts) facts.OreCounts.Add((pair.Key, pair.Value));
        facts.OreCounts.Sort((a, b) => a.Count != b.Count
            ? b.Count.CompareTo(a.Count) : StringComparer.Ordinal.Compare(a.Id, b.Id));
        if (unknownOres > 0) facts.OreCounts.Add(("", unknownOres));
        return facts;
    }
}

// 첫채집 (user 2026-11-27, work/2026-11/2026-11-27-첫채집-설계.md 1·2): the two groups of the rare finds as this game's object ids
// (the names in Core AIRareFinds, resolved once). PickFarm: gathered with a pick or bare hands. TellOnly: never chosen to break by
// the AI itself (only a goal that wants it), told when first seen.
public static class AIRareKinds
{
    private static HashSet<int> _pick, _tell;
    private static Dictionary<int, int> _give, _ore, _also;
    private static int? Resolve(string n) => Enum.TryParse(n, out ObjectID o) ? (int?)(int)o : null;
    private static void Ensure()
    {
        if (_give != null) return;
        _pick = AIRareFinds.IdsOf(AIRareFinds.PickFarmNames, Resolve);
        _tell = AIRareFinds.IdsOf(AIRareFinds.TellOnlyNames, Resolve);
        _give = AIRareFinds.TellGives(Resolve);
        _also = AIRareFinds.TellAlso(Resolve);
        var ore = new Dictionary<int, int>();
        foreach (var n in AIRareFinds.TellOnlyNames) { string o = AIRareFinds.OreOf(n); var b = Resolve(n); var i = o != null ? Resolve(o) : null; if (b.HasValue && b.Value > 0 && i.HasValue && i.Value > 0) ore[b.Value] = i.Value; }
        _ore = ore;
    }
    public static bool PickFarm(ObjectID id) { Ensure(); return _pick.Contains((int)id); }
    public static bool TellOnly(ObjectID id) { Ensure(); return _tell.Contains((int)id); }
    // the item a TellOnly object gives when broken by hand (None: an ore boulder, or not this game's)
    public static ObjectID TellGive(ObjectID id) { Ensure(); return _give.TryGetValue((int)id, out int i) ? (ObjectID)i : ObjectID.None; }
    // 재검수 N2: another item a goal may name for it (AmberBoulder: AmberLarva; None: none)
    public static ObjectID TellAlso(ObjectID id) { Ensure(); return _also.TryGetValue((int)id, out int i) ? (ObjectID)i : ObjectID.None; }
    // the ore an ore boulder gives to a drill (None: not an ore boulder)
    public static ObjectID OreOf(ObjectID id) { Ensure(); return _ore.TryGetValue((int)id, out int i) ? (ObjectID)i : ObjectID.None; }
}
