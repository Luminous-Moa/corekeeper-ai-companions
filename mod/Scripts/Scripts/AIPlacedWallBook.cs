// AIPlacedWallBook — 기지 설계 ①단계 B2 (설계 2026-11-15-기지설계-1단계 design.md 2.1 '놓은 벽 장부', 9장 B2 줄; 검수 M8): the game
// side of the world's placed-wall ledger (Core/AIPlacedWalls.cs, AIPlayers/<world>/placed-walls.json). Always on (no switch:
// the ledger is written with the base design off too (baseplan.off), so the walls placed before it runs are known). Reached from one line only: PlaceSkill's confirm of a placed
// tile item (AIPlace.cs, beside AIEdge.NotePlaced) — every wall placing goes through it (place goals rect: / line:, the move
// side's re-close, the edge fill, the dig's placeback). It changes no behaviour: a wall tile item only, the ledger in memory,
// one file written 5 s later off the game thread, never an exception out (logged).
//   Note    a wall tile item (ObjectInfo.tileType == wall) seen placed on tile → the ledger, if within 128 tiles of a world base
//           (main or outpost); the tiles of the ledger seen again with no wall are dropped (at most every 5 s: a tile whose sub
//           map is not loaded reads as the default wall, so it is kept)
//   B8b    the base design's map read (AIBasePlan.Facts): ForgetGone (the same 5 s rule and reader as Note), Ledger into its dig
//           facts; leaving the world (AIBasePlan.Left; with basearea.off and baseplan.off both in: HostedFrame, review-b8b 좋음 8):
//           FlushNow writes the waiting batch at once
//   The file is read once per world on the first note (a file that cannot be read now: the notes stay in memory, nothing is
//   written, read again 5 s later; a newer version: never written over).
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIPlacedWallBook
{
    public const float ReadAgainSeconds = 5f, ForgetSeconds = 5f;
    public const int SaveDelayMs = 5000;
    static string _world;
    static AIPlacedWalls _book = new AIPlacedWalls();
    static bool _read;
    static AIBasePlanStore.Load _lastLoad = AIBasePlanStore.Load.None;
    static bool _broken;   // 재검수 G10: this world's file was broken (kept as .bad): new walls are still noted and saved, but no ledger is given
    static float _readAt = -999f, _forgotAt = -999f;
    static readonly HostWallWatch _hostWatch = new HostWallWatch();
    static readonly List<HostPlacementSnap> _hostSnaps = new List<HostPlacementSnap>();
    // 검수 G6 (review-b1-b4.md): one 5 s batch per world's file; leaving a world writes its waiting batch at once (Book)
    static readonly Dictionary<string, AIBatchWriter> Writers = new Dictionary<string, AIBatchWriter>(StringComparer.Ordinal);
    static AIBatchWriter WriterFor(string path)
    {
        if (!Writers.TryGetValue(path, out var wr))
            Writers[path] = wr = new AIBatchWriter(SaveDelayMs, (p, text) =>
            {
                if (!AIBasePlanStore.SaveText(p, text, AIPlacedWalls.DiskFiles(null))) throw new System.IO.IOException($"{AIPlacedWalls.FileName} not saved to {p}");
            });
        return wr;
    }

    public static string PathOf(string world) => System.IO.Path.Combine(Application.persistentDataPath, AIPlacedWalls.RelPath(world));

    // PlaceSkill's confirm: item was seen placed with its footprint at tile
    public static void Note(World server, ObjectID item, int2 tile)
    {
        try
        {
            ObjectInfo info = PugDatabase.GetObjectInfo(item, 0);
            if (info == null || info.tileType != TileType.wall) return;
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w)) return;
            RecordWall(server, w, item, tile, AIAgent.Cur?.Name ?? "");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: note failed", e); }
    }

    // Records a wall observed on a fill fallback without overwriting a recent host placement.
    public static void NoteFallback(World server, ObjectID item, int2 tile, string by = AIPlacedWalls.UnknownBy)
    {
        try
        {
            if (item == ObjectID.None) return;
            ObjectInfo info = PugDatabase.GetObjectInfo(item, 0);
            if (info == null || info.tileType != TileType.wall) return;
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w)) return;
            var book = Book(w);
            if (AIPlacedWalls.KeepRecentHost(book.At(tile.x, tile.y), DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return;
            RecordWall(server, w, item, tile, string.IsNullOrEmpty(by) ? AIPlacedWalls.UnknownBy : by);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: fallback note failed", e); }
    }

    static void RecordWall(World server, string w, ObjectID item, int2 tile, string by)
    {
        var bases = new List<(int x, int y)>();
        foreach (var b in AIBase.WorldBases()) bases.Add((b.x, b.y));
        var book = Book(w);
        if (!book.Note(tile.x, tile.y, item.ToString(), by ?? "", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), bases)) return;
        Gone(server, book, "");
        AIPlayerSpikeMod.Log($"PLACEDWALLS: {item} at ({tile.x},{tile.y}) by {by} — {book.Count} wall(s){(_read ? "" : " (file not read yet: not saved)")}");
        if (_read) WriterFor(PathOf(w)).Post(PathOf(w), book.Write(), e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save failed", e));
    }

    public static bool ContainsWall(string world, int x, int y)
    {
        if (string.IsNullOrEmpty(world)) return false;
        try { return Book(world).Contains(x, y); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: contains check failed", e); return false; }
    }

    // 검수 G1 (review-b1-b4.md): the world's ledger for the dig rules (BaseDigFacts.Ledger) — null while its file is not read
    // (an IO failure now: read again 5 s later; a newer version: never), so the rules dig nothing then. State says which.
    // 기지 설계 B8b: the base design's map read takes it into its dig facts (AIBasePlan.Facts — a copy, AIBasePlanFacts.DigFacts).
    public static AIPlacedWalls Ledger(string world)
    {
        if (string.IsNullOrEmpty(world)) return null;
        try { var b = Book(world); return _read && !_broken ? b : null; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: ledger read failed", e); return null; }
    }
    public static string State => _broken ? "broken file kept as .bad (no ledger for the dig rules until the next world read)" : _read ? "read" : _lastLoad == AIBasePlanStore.Load.Future ? "newer version (not read)" : _lastLoad == AIBasePlanStore.Load.Unreadable ? "unreadable now" : "not read yet";

    // 기지 설계 B8b (impl-b1-b4 4번 'B8 몫'): the base design's map read (AIBasePlan.ReadDone) — the ledger's tiles seen again with no
    // wall dropped, as Note does (at most every 5 s; an unloaded tile reads as the default wall: kept), the file written 5 s later
    public static void ForgetGone(World server)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w) || server == null) return;
            var book = Book(w);
            if (Gone(server, book, " at the base design's read") > 0 && _read) WriterFor(PathOf(w)).Post(PathOf(w), book.Write(), e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save failed", e));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: forget failed", e); }
    }

    // the ledger's tiles seen again with no wall dropped (at most every 5 s: Note and the base design's read share the clock; an
    // unloaded tile reads as the default wall, so it is kept) — the book's one tile reader; the count dropped
    static int Gone(World server, AIPlacedWalls book, string at)
    {
        float now = Time.realtimeSinceStartup;
        if (now - _forgotAt < ForgetSeconds) return 0;
        _forgotAt = now;
        var tr = new AITileReader(server);
        var gone = tr.Ok ? book.Forget((x, y) => tr.HasWall(new int2(x, y), out _, out _, out _)) : new List<(int x, int y)>();
        if (gone.Count > 0) AIPlayerSpikeMod.Log($"PLACEDWALLS: {gone.Count} tile(s) seen again with no wall{at}, dropped: {string.Join(" ", gone.ConvertAll(g => $"({g.x},{g.y})"))}");
        return gone.Count;
    }

    // review-b8b 좋음 8 (HEAD): the world left with basearea.off and baseplan.off both in (AIBasePlan.Left is not reached then) —
    // AIBaseArea.Frame tells every frame whether a world is hosted; hosted → not: the waiting batch written at once
    sealed class HostTickState
    {
        public World Server;
        public string World;
        public uint LastTick;
        public bool HasTick;
        public int StepSeq;
        public void Reset() { Server = null; World = null; HasTick = false; StepSeq = 0; }
    }
    static bool _hosted;
    static readonly HostTickState _hostTick = new HostTickState();

    public static void HostedFrame(bool hosted, World server)
    {
        if (_hosted && !hosted) { FlushNow(); _hostWatch.Clear(); }
        if (!hosted) { _hostTick.Reset(); AIWallData.ClearHostPlacementQuery(); }
        _hosted = hosted;
        if (hosted && server != null && server.IsCreated) WatchHostFrame(server);
    }

    // Records a host-placed wall, skipping only a fresh non-host entry recorded within 1 second.
    static bool NoteHost(World server, string w, ObjectID item, int2 pos)
    {
        var book = Book(w);
        var prev = book.At(pos.x, pos.y);
        if (prev != null && prev.By != "호스트" && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - prev.Unix <= 1) return false;
        RecordWall(server, w, item, pos, "호스트");
        return true;
    }

    static void WatchHostFrame(World server)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldIdNow;
            if (string.IsNullOrEmpty(w)) return;
            if (_hostTick.Server != server || _hostTick.World != w)
            {
                _hostTick.Server = server;
                _hostTick.World = w;
                _hostTick.HasTick = false;
                _hostTick.StepSeq = 0;
                _hostWatch.Clear();
            }
            bool tickKnown = false;
            uint tick = 0;
            try
            {
                var nq = AIReadQuery<Unity.NetCode.NetworkTime>.Of(server);
                if (nq.CalculateEntityCount() == 1)
                {
                    var st = nq.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
                    if (st.IsValid) { tickKnown = true; tick = st.TickIndexForValidTick; }
                }
            }
            catch { }
            if (tickKnown && _hostTick.HasTick && tick == _hostTick.LastTick) return;
            int nextSeq = _hostTick.StepSeq + 1;
            AIWallData.ReadHostPlacements(server, _hostSnaps, nextSeq);
            _hostTick.StepSeq = nextSeq;
            if (tickKnown)
            {
                _hostTick.HasTick = true;
                _hostTick.LastTick = tick;
            }
            var book = Book(w);
            _hostWatch.Step(
                w,
                Time.realtimeSinceStartup,
                _hostSnaps,
                (x, y) => AIWallData.TryReadLoadedWall(server, new int2(x, y), out bool loaded, out bool hasWall, out ObjectID obj) ? (loaded, hasWall, (int)obj) : (false, false, 0),
                (x, y, obj) => NoteHost(server, w, (ObjectID)obj, new int2(x, y)));
            if (book.Count > 0 && Gone(server, book, " (주기 정리)") > 0 && _read)
                WriterFor(PathOf(w)).Post(PathOf(w), book.Write(), e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save failed", e));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: host watch failed", e); }
    }

    // 기지 설계 B8b (plan-b8 1.1 (마)): the world left (AIBasePlan.Left) — the waiting 5 s batch written at once
    public static void FlushNow()
    {
        try { if (_world != null && Writers.TryGetValue(PathOf(_world), out var wr)) wr.Flush(e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save on leaving the world failed", e)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("PLACEDWALLS: flush failed", e); }
        AIPlacedObjectBook.FlushNow();   // 기지 설계 ②단계 N0: the world left writes the placed-object ledger's waiting batch too (never throws)
        AIFarmPlotBook.FlushNow();   // the world's shared field ledger too (never throws)
    }

    // the world's ledger: read once per world (the notes made while it could not be read are kept and put in)
    static AIPlacedWalls Book(string w)
    {
        if (_world != w && _world != null && Writers.TryGetValue(PathOf(_world), out var left)) left.Flush(e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save on leaving the world failed", e));
        if (_world != w) { _world = w; _book = new AIPlacedWalls(); _read = false; _broken = false; _lastLoad = AIBasePlanStore.Load.None; _readAt = -999f; _forgotAt = -999f; }
        float now = Time.realtimeSinceStartup;
        if (!_read && now - _readAt >= ReadAgainSeconds)
        {
            _readAt = now;
            var load = AIPlacedWalls.TryLoad(PathOf(w), AIPlacedWalls.DiskFiles(AIPlayerSpikeMod.Log), out var fromFile);
            _lastLoad = load;
            if (load == AIBasePlanStore.Load.Read || load == AIBasePlanStore.Load.None || load == AIBasePlanStore.Load.Bad)
            {
                int memCount = _book.Count;
                fromFile.Merge(_book);
                _book = fromFile; _read = true; _broken = load == AIBasePlanStore.Load.Bad;
                AIPlayerSpikeMod.Log($"PLACEDWALLS: {PathOf(w)} {(load == AIBasePlanStore.Load.Read ? "read" : load == AIBasePlanStore.Load.Bad ? "broken (kept as .bad): the walls noted from now on are kept, but no ledger is given to the dig rules" : "not there yet")} — {_book.Count} wall(s)");
                if (memCount > 0) WriterFor(PathOf(w)).Post(PathOf(w), _book.Write(), e => AIPlayerSpikeMod.LogError("PLACEDWALLS: save failed", e));
            }
        }
        return _book;
    }
}
