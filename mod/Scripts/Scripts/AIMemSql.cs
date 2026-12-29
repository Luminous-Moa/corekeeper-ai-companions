// AIMemSql — the game side of the world memory database (기억 통합 SQLite 단계 A·B, 2026-11-15; design
// work/2026-11/2026-11-15-기억통합설계/design.md, report impl-ab.md). Stage E (load / save of every subsystem) is not done: the
// old files stay the memory the game writes and the bridge's fallback; the bridge reads the database (memSqlRead, on by
// default too) when its checks pass.
// Switch: ON BY DEFAULT since 2026-11-25 (user "일단 켜놓은채로 하고 재본 다음 최적화"; before: TEST ONLY, AIPlayers/memsql.on).
// AIPlayers/memsql.off (AIFileFlags snapshot) turns it off, read when a member's experience memory is loaded for a world
// (AIExperience.Rec, after ExpRecorder.Load). With that file NOTHING here runs: no writer, no thread, no database file, no
// log line, no allocation in the hooks (each hook is behind `if (AIMemSql.On)`, false while no feed exists).
// Without it: one AIMemWriter per world (AIPlayers/<world-id>/memory.sqlite, its own thread), one AIMemFeed per member,
// fed with the values the producers already make:
// - ExpRecorder.MemSink: every event line, goal start / continue / end (AIExpCore.cs)
// - AIMemory.Observe: one batch per observation tick (BeginObserve / EndObserve) with the cells in view / stood in,
//   the chests in view (presence; again every PresenceEverySecs), the chest tiles seen empty twice (absence), and the
//   kinds in view / in the bag or hand (AIKnowledge.Note: grants seen / held)
// - AIBase.NoteOpened / NoteButtonChests: a chest's contents as read (opened, placed, reread)
// Fresh start (design 11): the database is fed only from what happens after the attach — the old memory.json /
// known.json / events are never read into it (no MigrateLegacy, no prefill, no bases seed, no event recovery). Its own
// "already put in this play" sets decide what is new for it, not the old files. A refused database (another world's,
// a newer schema, unfinished) is left as it is and the switch does nothing more this play (said once).
// A chest's instance key is this play's ECS entity (writer epoch + the server World object + Index:Version): a chest seen
// after a rejoin is a new instance whose sameness with the old one is not confirmed (AIMemDb R3 rule).
// AIRecords.Pump / Flush / Stop call Pump / Flush / Stop here (one line each; nothing while no writer exists).
// B0b (2026-11-23, 기억 SQLite 단계 B; design v1 12.1, Core/AIMemLife.cs): the game's exit stops the writer too (QuitStop,
// an Application.quitting handler registered once when a writer is first made, after AIRecords' flush handler — the
// recorder's Writer is read before the attach —, removed at the mod's shutdown); the stop's status line and every closing
// of the connection (AIMemWriter.OnClosedDirect) are written at once past the log queue (LogDirect), so the exit leaves
// them in Player.log. A world change stops the writer and keeps the handler (the next writer's exit is the same one).
// Stage C (2026-11-15, report impl-c.md): when the writer is made, the game-knowledge catalog package named by
// AIPlayers/memsql-catalog/current.txt (Tools/knowledge/memcatalog.mjs) is posted as the first batch (the writer thread
// reads, checks and imports it in one transaction; a version imported before is only made active again). Without the
// folder nothing is imported and the database's catalog stays "not ready" (never "no recipe"). The tiles and drops of
// AIKnowledge (the knowledge graph's tile_is / drop rules) are fed as grants too (tile / drop), beside seen / held.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Unity.Entities;
using UnityEngine;

public static partial class AIMemSql
{
    private static bool _offFileSaid;
    public const string OffFile = "memsql.off";   // memsql 기본 켬 (2026-11-25): this file turns the database off
    public const double PresenceEverySecs = 30;
    // 기억 SQLite B4 (design v2 3.2 W4 W5): an ore / water tile seen again unchanged has its last_seen written this often
    // (ores as memory.json's dirty rule, 30 s; water is up to hundreds of tiles in view, 300 s). A change is written at once.
    public const long OreSeenEverySecs = 30, WaterSeenEverySecs = 300;

    private sealed class Member
    {
        public AIMemFeed feed;
        public bool observing;
        public readonly List<int> newSeen = new List<int>();
        public readonly HashSet<int> kindsSeen = new HashSet<int>(), kindsHeld = new HashSet<int>(), kindsFought = new HashSet<int>();
        public readonly HashSet<string> tilesKnown = new HashSet<string>(), dropsKnown = new HashSet<string>();
        public readonly HashSet<string> patternsKnown = new HashSet<string>(StringComparer.Ordinal), variantsKnown = new HashSet<string>(StringComparer.Ordinal);
        public readonly List<string> newTiles = new List<string>(), newDrops = new List<string>();
        public readonly Dictionary<string, long> chestPresence = new Dictionary<string, long>();
        public readonly AIMemChestReadGuard chestReadGuard = new AIMemChestReadGuard();
        // 기억 SQLite B4: a station instance's last presence written (PresenceEverySecs), a tile mark's last seen written
        // (OreSeenEverySecs / WaterSeenEverySecs; key (0 ore | 1 water, x, y)) — the database's own, of this play
        public readonly AIMemPresence stationPresence = new AIMemPresence();   // B13 R2: per instance and tile (a walking station)
        public readonly Dictionary<(int mark, int x, int y), long> markSeen = new Dictionary<(int mark, int x, int y), long>();
        public readonly HashSet<(int x, int y)> immuneOresCleared = new HashSet<(int, int)>();
        // 기억 SQLite B6 W12: the attach snapshot's parts not taken yet (their game state not loaded at the attach)
        public bool snapMemory, snapAvoid, snapTravel;   // snapTravel: B11 (the exit records, part travel)
        // 희귀 자연 채집물: a find's last presence written (PresenceEverySecs; key AIMemFeed.FindKey)
        public readonly Dictionary<string, long> findPresence = new Dictionary<string, long>();
    }

    private static AIMemWriter _writer;
    private static string _world;
    private static readonly Dictionary<string, Member> _members = new Dictionary<string, Member>();
    private static World _server; private static int _serverGen;
    private static bool _refusedSaid;
    private static volatile bool _off;   // the writer was refused / cannot load SQLite / stopped: the hooks do nothing more this play
    // B0b: made with the first writer (nothing while the switch is off); the main thread's id and its last game time for the
    // direct lines (a closing on the writer thread cannot read Time)
    private static AIMemLife _life;
    private static AIMemLife Life => _life ?? (_life = new AIMemLife(h => Application.quitting += h, h => Application.quitting -= h, QuitStop, Direct));
    private static int _mainThread = -1;
    private static float _lastT;

    private static string Root => Path.Combine(Application.persistentDataPath, "AIPlayers");

    // true while the current member has a feed in the current world (the hooks' guard; false whenever the switch is off)
    public static bool On
    {
        get
        {
            if (_writer == null || _off) return false;
            var a = AIAgent.Cur;
            return a != null && _world == AIPlayerSpikeMod.WorldId && _members.ContainsKey(a.Id);
        }
    }

    // True when SQLite is enabled (not disabled via memsql.off or stopped) but has not attached for this member yet.
    internal static bool PendingAttach
    {
        get
        {
            if (_off || On) return false;
            if (_writer != null && (_writer.Refused != null || _writer.Off)) return false;
            try { return !AIFileFlags.Exists(Path.Combine(Root, OffFile)); }
            catch { return true; }
        }
    }

    // 기억 SQLite B5 W9 (design v2 3.2 W9, v3 2.1 W9): the world feed (Member null: the shared records — the world's talk),
    // made with the writer; its own guard, apart from the members' On: a writer, not off, and the world now is its world
    private static AIMemFeed _worldFeed;
    public static bool WorldOn => _writer != null && !_off && !_writer.Off && _worldFeed != null && _world == AIPlayerSpikeMod.WorldId;

    private static Member Cur { get { var a = AIAgent.Cur; return a != null && _members.TryGetValue(a.Id, out var m) ? m : null; } }

    // AIExperience.Rec, after ExpRecorder.Load: the member's feed for this world, or null (switch off, refused)
    public static AIMemFeed Attach(string world, string member, string sess, double play)
    {
        bool on = true;
        // review-chatinc-2 사소-3: the off file not readable — on (the default), said once in the log
        try { on = !AIFileFlags.Exists(Path.Combine(Root, OffFile)); }
        catch (Exception e) { if (!_offFileSaid) { _offFileSaid = true; AIPlayerSpikeMod.Log($"MEMSQL: {OffFile} could not be checked ({e.GetType().Name}: {e.Message}); the memory database stays on (the default)"); } }
        if (!on)
        {
            if (_writer != null) StopWriter("memsql.off");
            _off = true;
            return null;
        }
        if (string.IsNullOrEmpty(world) || string.IsNullOrEmpty(member)) return null;
        try
        {
            if (_writer != null && _world != world) StopWriter("world change");
            if (_writer == null)
            {
                _writer = new AIMemWriter(AIMemDb.PathFor(Root, world), world);
                _world = world; _refusedSaid = false; _off = false;
                _worldFeed = new AIMemFeed(_writer, null); _leftOutSaid.Clear();   // B5 W9
                _mainThread = Thread.CurrentThread.ManagedThreadId; _lastT = Time.realtimeSinceStartup;
                Life.Started(_writer);   // B0b: its closings said directly; the exit handler (once)
                AIPlayerSpikeMod.Log($"SWITCH-FILE memory sqlite: ON (default; AIPlayers/memsql.off turns it off: the world's memory database {_writer.Path} gets the new records too; the old files are still written; writer epoch {_writer.Epoch.Substring(0, 8)}, sqlite {AISqliteNative.Version()})");
                PostCatalog();
            }
            if (_writer.Refused != null || _writer.Off) return null;
            var m = new Member { feed = new AIMemFeed(_writer, member) };
            _members[member] = m;
            m.feed.Session(sess, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), play);
            return m.feed;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: attach failed; off for this member", e); return null; }
    }

    // the catalog package of AIPlayers/memsql-catalog (only its current.txt is read here; the package on the writer thread)
    private static void PostCatalog()
    {
        try
        {
            var pkg = AIMemCatalogImport.FromFolder(Path.Combine(Root, AIMemCatalogImport.Folder), out string why);
            if (pkg == null) { AIPlayerSpikeMod.Log($"MEMSQL: no game-knowledge catalog package ({why}): the database's catalog stays not ready"); return; }
            pkg.GameVersion = Application.version;   // a version mismatch warns but still allows import and activation
            long n = AIMemFeed.PostCatalog(_writer, pkg);
            AIPlayerSpikeMod.Log($"MEMSQL: catalog {pkg.CatalogId} posted for import / activation (#{n}; checked and imported by the writer thread)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: catalog package not posted", e); }
    }

    // ------------------------------------------------------------------ the writer's life (AIRecords)

    public static void Pump()
    {
        var w = _writer; if (w == null) return;
        _lastT = Time.realtimeSinceStartup;
        if (_moreOwed.Count > 0) { var owed = _moreOwed.ToArray(); _moreOwed.Clear(); foreach (var o in owed) ContinueMore(o); }   // kept by a flush
        w.Pump(l => AIPlayerSpikeMod.Log(l), Ack);
        if ((w.Refused != null || w.Dead) && !_refusedSaid)
        {
            _refusedSaid = true; _off = true;   // review 2026-11-15: no more batches made and dropped by the hooks this play
            AIPlayerSpikeMod.Log($"MEMSQL: the memory database is off for this play ({w.Refused ?? "the writer stopped"}); the hooks do nothing more ({w.StatusLine()})");
            // 기억 SQLite B10 (B2 review S7): said in the chat as well, once — the queue past its cap and every other way the writer
            // goes off for this play (the bridge cannot tell why: it sees the database stop and answers from the files, "멈춤")
            AIPlayerSpikeMod.Reply($"[기억] 기억 DB 기록이 이번 판 동안 꺼짐({OffWhy(w.Refused, w.Dead)}) — 기억은 파일로 이어 감", ChatKind.Memsql);
        }
    }

    // the writer off for this play, in the chat's words (the log line keeps the writer's own)
    internal static string OffWhy(string refused, bool dead) => refused != null && refused.StartsWith("queue full", StringComparison.Ordinal) ? "기록 큐가 넘침"
        : refused != null ? "기억 DB를 쓸 수 없음" : dead ? "기록 스레드가 멈춤" : "기록이 멈춤";

    // chatinc (memsql 읽기 기본 켬 준비 2.5): at the frame's Pump, a talk chunk answered with More — that member's next chunk (its
    // feed has the values; the member still attached to this writer, the writer not off). A flush (a leave) only keeps such an
    // ACK (AckFlush: the flush is not made longer by new chunks; the next Pump posts it); a stop (world change, the exit, the
    // mod's shutdown) drops it — the cursor keeps where it got to and the next attach reads on
    private static readonly List<AIMemAck> _moreOwed = new List<AIMemAck>();
    private static void Ack(AIMemAck a)
    {
        AckSay(a);
        ContinueMore(a);
    }

    private static void ContinueMore(AIMemAck a)
    {
        if (a.Member == null || _writer == null || !_members.TryGetValue(a.Member, out var m)) return;
        if (!a.More)
        {
            if (a.Kind == "cells_sync") m.feed.CellsDone(a);
            return;
        }
        if (_off) return;
        if (a.Kind == "cells_sync") m.feed.CellsAgain(a);
        else if (a.Kind == "exp_backfill") m.feed.BackfillAgain(a);
        else m.feed.TalkAgain(a);
    }

    private static void AckFlush(AIMemAck a)
    {
        AckSay(a);
        if (a.More) _moreOwed.Add(a);
        else if (a.Kind == "cells_sync" && a.Member != null && _members.TryGetValue(a.Member, out var m)) m.feed.CellsDone(a);
    }

    // an ACK that is not a success (rejected: resolved without its rows; conflict: another batch under a committed id) is
    // said with what it was (the writer's note has the reason too); a success needs nothing on the game side yet
    private static void AckSay(AIMemAck a)
    {
        if (a.Rejected != null || a.Conflict) AIPlayerSpikeMod.Log($"MEMSQL: NOT stored: {a} ({a.Kind}{(a.Member != null ? ", " + a.Member : "")})");
    }

    public static void Flush(string why, int timeoutMs)
    {
        var w = _writer; if (w == null) return;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var m in _members.Values) { try { FlushCells(m, nowUnix); if (m.observing) { m.observing = false; m.feed.End(); } } catch { } }
        bool ok = w.Flush(timeoutMs);
        if (!ok) AIPlayerSpikeMod.Log($"MEMSQL: flush ({why}) NOT finished: {w.StatusLine()}");
        w.Pump(l => AIPlayerSpikeMod.Log(l), AckFlush);
    }

    // mod shutdown (AIRecords.Stop; a reload too: the connection is closed, no handle left behind, the exit handler removed)
    public static void Stop(string why)
    {
        StopWriter(why);
        _life?.Unhook();
    }

    // B0b: the game's exit (Application.quitting, after AIRecords' flush); a second call finds no writer. Review S1: short
    // waits (QuitFlushMs, QuitJoinMs) — AIRecords' "quit" flush just gave the writer its 3 s, so the exit is not held twice
    public const int QuitFlushMs = 300, QuitJoinMs = 300;
    private static void QuitStop() { try { StopWriter("quit", QuitFlushMs, QuitJoinMs); } catch { } }

    // world change, the exit, mod shutdown: Core/AIMemLife.Stop (what is queued written, 3 s at most; closed; the status line direct)
    private static void StopWriter(string why, int timeoutMs = 3000, int joinMs = 1000)
    {
        var w = _writer; if (w == null) return;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var m in _members.Values) { try { FlushCells(m, nowUnix); if (m.observing) { m.observing = false; m.feed.End(); } } catch { } }
        try { Life.Stop(w, why, l => AIPlayerSpikeMod.Log(l), AckSay, timeoutMs, joinMs); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("MEMSQL: stop failed", e); }
        _writer = null; _world = null; _members.Clear(); _moreOwed.Clear(); _server = null; _worldFeed = null;
    }

    // B0b: a line written at once past the log queue; any thread (the writer's own when it closes on a fault)
    private static void Direct(string line)
    {
        try { AIPlayerSpikeMod.LogDirect(Thread.CurrentThread.ManagedThreadId == _mainThread ? Time.realtimeSinceStartup : _lastT, line); } catch { }
    }
}
