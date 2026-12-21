// AIMemDb — the world's memory database AIPlayers/<world-id>/memory.sqlite (기억 통합 SQLite 단계 A·B, 2026-11-15;
// design work/2026-11/2026-11-15-기억통합설계/design.md 2, 5, 9, 11). One connection, owned by AIMemWriter's thread.
// - Create: a new file is built under a temporary name (schema + database_meta with ready=1 in one transaction), closed
//   and moved into place, so a file at the path is always a finished database (design 11.2: not shown as ready before
//   it is). An existing file is never deleted, emptied or created again: a file that is not this world's database, has
//   an unknown schema, a different generation than the writer expects, or cannot be read is REFUSED (AIMemDbRefused) and
//   nothing is written (design 11.3: a load failure is not covered by a new empty database).
// - database_meta: world_id, generation_id (a UUID made at creation; a new memory = a new generation), schema_version,
//   committed_sequence (the read boundary: +1 per committed batch, in the same transaction as the batch's rows, so a
//   rolled-back batch uses no number and a restart goes on after the last committed one — design 9.3).
// - write_batches: every resolved batch (UUID, producer epoch + accepted number, input hash, its committed sequence):
//   a batch handed again after its commit (its ACK lost) is answered with the original sequence and applied once.
// - Apply: BEGIN IMMEDIATE; the batch's events, their entity links, goal runs, chest observations (with the R3
//   identity rule below), cells, knowledge grants, utterances and exposure receipts; write_batches; the new
//   committed_sequence; COMMIT. Any error rolls everything back (the writer retries the same batch: R1).
// - R3 (design 3.1, 5.2, 8.2): a chest instance seen for the first time at a tile where this member last saw another
//   instance (and never saw the tile empty since) is linked to it as "same_occupancy_unconfirmed" and marked
//   identity=unconfirmed. v_chest_current takes, per member and tile, only the newest instance's newest contents;
//   v_chest_alternatives lists the older instances' contents there (history / unconfirmed sameness, never added);
//   v_stock_current sums over tiles only (two chests seen at two tiles are independent).
// - Ids of design 3.1: an ExpRecorder event keeps (member, source, session, source event id) — "e:1" of two members never
//   meet; entities are (kind, scope, catalog_id, source_id): an object kind (one per game ObjectID name, scope game, catalog '' until stage C binds a
//   catalog version), a chest instance (scope world), a goal run (scope member:<id>), a player name (unresolved).
// - Stage C (2026-11-15, report impl-c.md): schema 2 adds the game-knowledge catalog (catalog_versions, catalog_nodes,
//   catalog_relations, catalog_activations; Schema2). An A·B database (schema 1) gets the empty tables at its next open
//   (Migrations[1]); its rows are not touched. A catalog version is imported by an AIMemCatalogImport record through this
//   same writer, in one transaction, and only then made active (database_meta.active_catalog). Its object kinds are the
//   common object_kind entities (catalog_id '') — the ones observations and grants already name — linked per version by
//   catalog_nodes.kind_entity. What a member may read of it is the bridge reader's (Tools/ai-bridge/memdb-catalog.mjs:
//   the knowledge graph's own openView rules over this member's grants), not a table here.
// Unity-free (Tools/core-tests MemDbTests; monocheck MemDbCheck).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

public sealed class AIMemDbRefused : Exception
{
    public AIMemDbRefused(string msg) : base(msg) { }
}

// B2 (design v2 3.1b): the writer's own "this record breaks a rule" — the same input fails the same way on every try
// (AIMemWriter: a data failure, rejected after one more try)
public sealed class AIMemInvalid : Exception
{
    public AIMemInvalid(string msg) : base(msg) { }
}

public sealed class AIMemDb : IDisposable
{
    public const int SchemaVersion = AIMemSchema.SchemaVersion;
    public const string Schema1 = AIMemSchema.Schema1;
    public const string Schema2 = AIMemSchema.Schema2;
    public const string Schema3 = AIMemSchema.Schema3;
    public const string Schema4 = AIMemSchema.Schema4;
    public const string Schema5 = AIMemSchema.Schema5;
    public const string Schema6 = AIMemSchema.Schema6;
    public const string FileName = "memory.sqlite";
    public const long DefaultJournalSizeLimit = 50L * 1024 * 1024;

    public readonly string Path, WorldId;
    public string GenerationId { get; private set; }
    public long Committed { get; private set; }
    public bool Created { get; private set; }   // this open made the file
    private AISqlite _c;
    public AISqlite Connection => _c;

    // tests: run inside the transaction just before COMMIT (a throw rolls the batch back)
    public Action<AIMemBatch> BeforeCommit;

    // chatinc (memsql 읽기 기본 켬 준비 2.5): the talk part reads at most this much in one batch (the first read of a long chat
    // file goes in chunks, the other batches in between); the members' time lines are read once per state of their event files
    public const int TalkChunkLinesDefault = 2000;   // design 5000; measured (50 MB, four members): 2000 keeps the other batches' wait under 0.35 s (5000: 0.77 s), the total the same
    public const long TalkChunkBytesDefault = 4L << 20;
    public const int CellsChunkDefault = 4000;
    public const int BackfillChunkDefault = 500;
    public int TalkChunkLines = TalkChunkLinesDefault;
    public long TalkChunkBytes = TalkChunkBytesDefault;
    public int CellsChunkSize = CellsChunkDefault;
    public int BackfillChunkLines = BackfillChunkDefault;
    private readonly AIChatReplay.TimeLineCache _timeLines = new AIChatReplay.TimeLineCache();
    private readonly Dictionary<(string member, string coordSys, string state, int cellSize), HashSet<long>> _cellsSyncCache = new Dictionary<(string, string, string, int), HashSet<long>>();

    private AIMemDb(string path, string world) { Path = path; WorldId = world; }

    public static string PathFor(string aiPlayersRoot, string worldId) => System.IO.Path.Combine(aiPlayersRoot, worldId ?? "", FileName);

    // ------------------------------------------------------------------ open

    // Opens (and when the file is missing, creates) the world's database. expectGeneration: the generation this writer saw
    // before (null at the first open of a process). Throws AIMemDbRefused (nothing written) or AISqliteException.
    public static AIMemDb Open(string path, string worldId, string expectGeneration = null, int busyMs = 1000, long journalSizeLimit = DefaultJournalSizeLimit)
    {
        if (string.IsNullOrEmpty(worldId)) throw new AIMemDbRefused("no world id");
        var db = new AIMemDb(path, worldId);
        if (!File.Exists(path))
        {
            // a -wal / -shm left without its database (the file removed by hand, a crash of something else): a new file moved
            // in under that name could be given those pages by SQLite. Not made over them (review 2026-11-15)
            if (File.Exists(path + "-wal") || File.Exists(path + "-shm"))
                throw new AIMemDbRefused($"{System.IO.Path.GetFileName(path)}-wal / -shm are there without the database: no new database made over them (left as they are)");
            db.Created = Create(path, worldId);
        }
        db._c = AISqlite.Open(path, create: false, readOnly: false, busyMs: busyMs);
        try { db.Verify(expectGeneration, journalSizeLimit); }
        catch { db._c.Close(); db._c = null; throw; }
        return db;
    }

    // Builds the database under a temporary name and moves it in. False when another writer put a file there meanwhile.
    private static bool Create(string path, string worldId)
    {
        string dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".creating-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        try
        {
            using (var c = AISqlite.Open(tmp, create: true))
            {
                c.Exec("PRAGMA foreign_keys=ON");
                c.Exec("BEGIN IMMEDIATE");
                c.Exec(Schema1);
                c.Exec(Schema2);
                c.Exec(Schema3);
                c.Exec(Schema4);   // B2: a new database is made at schema 4 at once (nothing to fill: it has no event)
                c.Exec(Schema5);   // B11: and at schema 5 (utterances.line_json)
                c.Exec(Schema6);   // B11 재검수: and 6 (utterances.file_line)
                c.Run("INSERT INTO database_meta(id, world_id, generation_id, schema_version, committed_sequence, created_utc, ready) VALUES(1, ?, ?, ?, 0, ?, 1)",
                    worldId, Guid.NewGuid().ToString("N"), SchemaVersion, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                c.Exec("COMMIT");
            }
        }
        catch { DeleteTemp(tmp); throw; }   // review 2026-11-15: a failed creation leaves no .creating-* behind (the next try makes its own)
        try { File.Move(tmp, path); return true; }
        catch (IOException) when (File.Exists(path)) { DeleteTemp(tmp); return false; }
        catch { DeleteTemp(tmp); throw; }
    }

    private static void DeleteTemp(string tmp)
    {
        foreach (var f in new[] { tmp, tmp + "-journal", tmp + "-wal", tmp + "-shm" }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
    }

    // Reads first, changes nothing until the file is known to be this world's finished database (only then WAL is set:
    // a foreign SQLite file is never switched to WAL). A file SQLite cannot read (not a database, corrupt) is refused;
    // a busy one is not decided here (the writer tries again).
    private void Verify(string expectGeneration, long journalSizeLimit)
    {
        List<string[]> r;
        try
        {
            _c.Exec("PRAGMA foreign_keys=ON");
            if (_c.ScalarLong("PRAGMA foreign_keys", 0) != 1) throw new AIMemDbRefused("foreign keys cannot be turned on");
            if (_c.Scalar("SELECT name FROM sqlite_master WHERE type='table' AND name='database_meta'") == null)
                throw new AIMemDbRefused("not a memory database (no database_meta): left as it is");
            r = _c.Rows("SELECT world_id, generation_id, schema_version, committed_sequence, ready FROM database_meta WHERE id = 1");
        }
        catch (AISqliteException e) when (!e.Busy) { throw new AIMemDbRefused("cannot be read as a memory database (" + e.Message + "): left as it is"); }
        if (r.Count != 1) throw new AIMemDbRefused("database_meta has no row: left as it is");
        string w = r[0][0], g = r[0][1];
        int v = int.Parse(r[0][2], CultureInfo.InvariantCulture);
        if (r[0][4] != "1") throw new AIMemDbRefused("the database was not finished (ready=0): left as it is");
        if (w != WorldId) throw new AIMemDbRefused($"the database belongs to world {w}, not {WorldId}: left as it is");
        if (v > SchemaVersion) throw new AIMemDbRefused($"schema version {v} is newer than this mod's {SchemaVersion}: left as it is");
        if (expectGeneration != null && g != expectGeneration) throw new AIMemDbRefused($"generation changed ({expectGeneration} -> {g}): the memory was started again by someone else; not written");
        string jm = _c.Scalar("PRAGMA journal_mode=WAL");
        if (!string.Equals(jm, "wal", StringComparison.OrdinalIgnoreCase)) throw new AIMemDbRefused("WAL mode not available (journal_mode " + jm + ")");
        _c.Exec("PRAGMA synchronous=NORMAL");
        if (journalSizeLimit >= 0) _c.Exec("PRAGMA journal_size_limit=" + journalSizeLimit.ToString(CultureInfo.InvariantCulture));
        if (v < SchemaVersion) AIMemSchema.Migrate(_c, v);
        GenerationId = g;
        Committed = long.Parse(r[0][3], CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ apply

    // More: a talk / cells_sync / exp_backfill chunk stopped at its limit (the feed posts the next one); Note: writer note
    public struct Result { public long Committed; public bool Duplicate, Conflict; public string Rejected; public bool More; public int NextOffset; public string Note; }

    // One batch in one transaction. A batch already committed (same id) answers its first sequence (Duplicate) when the
    // records are the same, Conflict when they are not; neither applies anything.
    public Result Apply(AIMemBatch b, long nowUtc)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _c.Exec("BEGIN IMMEDIATE");
        bool done = false;
        try
        {
            using (var s = _c.Prepare("SELECT input_hash, committed_sequence, status, reason FROM write_batches WHERE batch_uuid = ?"))
            {
                s.Bind(1, b.Id);
                if (s.Step())
                {
                    string h = s.Text(0), st = s.Text(2), why = s.Text(3); long seq = s.Long(1);
                    s.Dispose();
                    _c.Exec("ROLLBACK"); done = true;
                    // the original answer: a batch rejected the first time is still rejected (with its reason)
                    return new Result { Committed = seq, Duplicate = h == b.Hash, Conflict = h != b.Hash, Rejected = h == b.Hash && st == "rejected" ? why ?? "rejected" : null };
                }
            }
            long next = _c.ScalarLong("SELECT committed_sequence FROM database_meta WHERE id = 1", 0) + 1;
            var packages = new Dictionary<int, string>();
            string rejected = Check(b, packages, out string checkNote);
            var tx = new AIMemApply(_c, next, nowUtc, packages, _timeLines, TalkChunkLines, TalkChunkBytes, _cellsSyncCache, CellsChunkSize, BackfillChunkLines);
            if (rejected == null)
                for (int i = 0; i < b.Records.Count; i++) tx.Do(b, i);
            _c.Run("INSERT INTO write_batches(batch_uuid, producer_epoch, source_seq, input_hash, committed_sequence, member_id, kind, records, status, reason, committed_utc) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                b.Id, b.Epoch ?? "", b.SourceSeq, b.Hash, next, b.Member, b.Kind, b.Records.Count, rejected == null ? "applied" : "rejected", rejected, nowUtc);
            _c.Run("UPDATE database_meta SET committed_sequence = ? WHERE id = 1", next);
            BeforeCommit?.Invoke(b);
            _c.Exec("COMMIT"); done = true;
            Committed = next;
            // chatinc: a talk part's note says the whole batch's time too (its commit: the WAL pages of the lines it put in)
            string note = rejected == null && tx.Note != null ? tx.Note + $" (the batch {(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000 / System.Diagnostics.Stopwatch.Frequency} ms with its commit)" : null;
            if (rejected == null && checkNote != null) note = note == null ? checkNote : checkNote + "; " + note;
            return new Result { Committed = next, Rejected = rejected, More = rejected == null && tx.More, NextOffset = rejected == null ? tx.NextOffset : 0, Note = note };
        }
        finally
        {
            if (!done) { _cellsSyncCache.Clear(); try { if (_c.InTransaction) _c.Exec("ROLLBACK"); } catch { } }
        }
    }

    // B2 (design v2 3.1b): a batch whose apply fails the same way again (AIMemWriter: a data failure on its second try, an
    // unknown one after its tries and a test write) is resolved as rejected in a small transaction of its own — its number
    // used, write_batches status 'rejected' with the reason, no rows — so the batches after it go on. Already resolved under
    // this id (by a try whose ACK was lost): its first answer, nothing written.
    public Result Reject(AIMemBatch b, long nowUtc, string reason)
    {
        _c.Exec("BEGIN IMMEDIATE");
        bool done = false;
        try
        {
            var have = _c.Rows("SELECT input_hash, committed_sequence, status, reason FROM write_batches WHERE batch_uuid = ?", b.Id);
            if (have.Count == 1)
            {
                _c.Exec("ROLLBACK"); done = true;
                string h = have[0][0], st = have[0][2], why = have[0][3]; long seq = long.Parse(have[0][1], CultureInfo.InvariantCulture);
                return new Result { Committed = seq, Duplicate = h == b.Hash, Conflict = h != b.Hash, Rejected = h == b.Hash && st == "rejected" ? why ?? "rejected" : null };
            }
            long next = _c.ScalarLong("SELECT committed_sequence FROM database_meta WHERE id = 1", 0) + 1;
            _c.Run("INSERT INTO write_batches(batch_uuid, producer_epoch, source_seq, input_hash, committed_sequence, member_id, kind, records, status, reason, committed_utc) VALUES(?,?,?,?,?,?,?,?,'rejected',?,?)",
                b.Id, b.Epoch ?? "", b.SourceSeq, b.Hash, next, b.Member, b.Kind, b.Records.Count, reason, nowUtc);
            _c.Run("UPDATE database_meta SET committed_sequence = ? WHERE id = 1", next);
            _c.Exec("COMMIT"); done = true;
            Committed = next;
            return new Result { Committed = next, Rejected = reason };
        }
        finally
        {
            if (!done) { try { if (_c.InTransaction) _c.Exec("ROLLBACK"); } catch { } }
        }
    }

    // B2 (design v2 3.1b '모르는 실패'): can the database take a write at all (BEGIN IMMEDIATE; ROLLBACK)? Null: yes; else why
    // not. It says only that the database is writable, not that the failing batch is the cause
    public string TestWrite()
    {
        try { _c.Exec("BEGIN IMMEDIATE"); _c.Exec("ROLLBACK"); return null; }
        catch (Exception e) { try { if (_c.InTransaction) _c.Exec("ROLLBACK"); } catch { } return e.GetType().Name + ": " + e.Message; }
    }

    // References the writer can check before applying anything (a receipt for an utterance this database never got):
    // such a batch can never succeed, so it is resolved as rejected (its number used, no rows) instead of blocking the
    // queue for ever. Errors that may pass on a retry (busy, disk) are not decided here.
    private string Check(AIMemBatch b, Dictionary<int, string> packages, out string checkNote)
    {
        checkNote = null;
        int activations = 0;
        foreach (var r in b.Records) if (r is AIMemCatalogImport ci && ci.Activate) activations++;
        if (activations > 1) return "more than one catalog activation in one batch";
        for (int i = 0; i < b.Records.Count; i++)
            if (b.Records[i] is AIMemCatalogImport cat)
            {
                string why = CheckCatalog(b, cat, out string text, out string warning);
                if (why != null) return why;
                if (warning != null) checkNote = checkNote == null ? warning : checkNote + "; " + warning;
                packages[i] = text;   // null: imported before (the same bytes): activation only
            }
        var inBatch = new Dictionary<string, string>();   // utterance id -> its space
        foreach (var r in b.Records) if (r is AIMemUtterance u && u.UtteranceId != null) inBatch[u.UtteranceId] = u.Space ?? "world";   // B2: a null id is rejected below (it threw here, retried for ever)
        for (int i = 0; i < b.Records.Count; i++)
        {
            var r = b.Records[i];
            if (r is AIMemExposure x)
            {
                // design 9.1: the mod checks the member, the utterance and its space before a receipt is written. The feed
                // posts every receipt in a batch of its own (AIMemFeed.Exposure), so a rejected one takes nothing else with it
                if (string.IsNullOrEmpty(x.Member) || string.IsNullOrEmpty(x.ExposureId) || string.IsNullOrEmpty(x.UtteranceId)) return "exposure receipt without member / exposure id / utterance id";
                if (b.Member != null && b.Member != x.Member) return $"exposure receipt for member {x.Member} in a batch of {b.Member}";
                if (x.State != "prepared" && x.State != "delivered" && x.State != "failed" && x.State != "uncertain") return "exposure state " + x.State;
                if (!inBatch.TryGetValue(x.UtteranceId, out string space)) space = _c.Scalar("SELECT space FROM utterances WHERE utterance_id = ?", x.UtteranceId);
                if (space == null) return "exposure of unknown utterance " + x.UtteranceId;
                // the spaces an utterance can be in: the world's talk (every member), a member's own ("member:<id>": that member only)
                if (space != "world" && space != "member:" + x.Member) return $"exposure of utterance {x.UtteranceId} (space {space}) to member {x.Member}: not in that member's reach";
            }
            int ev = r is AIMemChest ch ? ch.EventIndex : r is AIMemCells ce ? ce.EventIndex : r is AIMemGrant gt ? gt.EventIndex
                : r is AIMemExit xr ? xr.EventIndex : r is AIMemStation sn ? sn.EventIndex : r is AIMemPlaced pl ? pl.EventIndex : r is AIMemMarks tm ? tm.EventIndex : r is AIMemFind fd ? fd.EventIndex : -2;
            if (ev != -2 && (ev < 0 || ev >= i || !(b.Records[ev] is AIMemEvent))) return $"record {i} ({r.Tag}) has no evidence event before it in the batch";
            string bad = Invalid(r, i, b);
            if (bad != null) return $"record {i} ({r.Tag}): {bad}";
            // B11 (schema 5, design 3.3): the chat file's line must be JSON (line_json's CHECK) — known before anything is written
            if (r is AIMemUtterance ul && !string.IsNullOrEmpty(ul.LineJson) && _c.ScalarLong("SELECT json_valid(?)", 0, ul.LineJson) != 1)
                return $"record {i} ({r.Tag}): utterance {ul.UtteranceId}: its chat file line is not JSON";
        }
        return null;
    }

    // B2 (design v2 3.1a-3): a record that can only fail when applied — a value outside what its table allows (CHECK), an
    // empty key or member (NOT NULL / the key), an index to no event — is known before anything is written: the batch is
    // rejected at once (resolved, no rows) instead of failing on every try. The rows the writer derives itself
    // (AIMemRules: places, about, plan steps, zones) cannot be wrong this way: they are not checked here.
    private static string Invalid(AIMemRec r, int i, AIMemBatch b)
    {
        switch (r)
        {
            case AIMemEvent e:
                return e.Kind == null ? "an event without a kind" : null;
            case AIMemGoalRun g:
                if (string.IsNullOrEmpty(g.Member) || string.IsNullOrEmpty(g.RunId)) return "a goal run without member / run id";
                if (g.Phase != "start" && g.Phase != "continue" && g.Phase != "end") return "goal run phase " + (g.Phase ?? "(none)");
                if (g.EventIndex >= 0 && (g.EventIndex >= i || !(b.Records[g.EventIndex] is AIMemEvent))) return "its event index names no event before it";
                if (g.NearbyKnown && g.Phase != "end") return "people near at a goal run's " + g.Phase + " (only an end has them)";   // B3 W2
                if (g.NearbyKnown && (g.Nearby == null || g.Nearby.Exists(string.IsNullOrEmpty))) return "an empty name among the people near";
                return null;
            case AIMemChest c:
                if (string.IsNullOrEmpty(c.Member)) return "a chest look without member";
                if (c.Aspect != "contents" && c.Aspect != "presence" && c.Aspect != "absence") return "chest aspect " + (c.Aspect ?? "(none)");
                return c.Aspect != "absence" && string.IsNullOrEmpty(c.InstanceKey) ? "a chest seen without its instance key" : null;
            case AIMemCells ce:
                if (string.IsNullOrEmpty(ce.Member) || ce.CoordSys == null) return "cells without member / coordinate system";
                return ce.State != "seen" && ce.State != "visited" ? "cells state " + (ce.State ?? "(none)") : null;
            case AIMemGrant gt:
                return string.IsNullOrEmpty(gt.Member) || string.IsNullOrEmpty(gt.Target) || string.IsNullOrEmpty(gt.GrantType) ? "a grant without member / target / grant type" : null;
            case AIMemExit x:   // B3 W8
                return string.IsNullOrEmpty(x.Member) || string.IsNullOrEmpty(x.Key) ? "an exit result without member / exit key" : null;
            case AIMemPlaced p:   // B3 W7
                if (string.IsNullOrEmpty(p.Member) || string.IsNullOrEmpty(p.InstanceKey)) return "a placing without member / instance key";
                return p.Object != "chest" && p.Object != "station" ? "placed object " + (p.Object ?? "(none)") : null;
            case AIMemStation st:   // B3 W7 / B4 W6
                if (string.IsNullOrEmpty(st.Member)) return "a station look without member";
                if (st.Aspect != "presence" && st.Aspect != "absence") return "station aspect " + (st.Aspect ?? "(none)");
                return st.Aspect == "presence" ? (string.IsNullOrEmpty(st.InstanceKey) ? "a station seen without its instance key" : null)
                    : string.IsNullOrEmpty(st.KindName) ? "a station absence without its kind" : null;
            case AIMemMarks tm:   // B4 W4 W5
                if (string.IsNullOrEmpty(tm.Member) || tm.CoordSys == null) return "tile marks without member / coordinate system";
                if (tm.Mark != "ore" && tm.Mark != "water" && tm.Mark != "farm") return "tile mark " + (tm.Mark ?? "(none)");
                foreach (var it in tm.Items)
                    if (it == null || (it.State != "present" && it.State != "gone" && it.State != "seen")) return "tile mark state " + (it?.State ?? "(none)");
                return null;
            case AIMemSnapshot s:   // B6 W12
                if (string.IsNullOrEmpty(s.Member)) return "a state snapshot without member";
                if (s.Part != "memory" && s.Part != "avoid" && s.Part != "travel") return "state snapshot part " + (s.Part ?? "(none)");   // travel: B11
                foreach (var f in s.Finds)   // B11 (design 2.2-a 4)
                    if (f == null || string.IsNullOrEmpty(f.KindName) || f.KindId <= 0 || f.W < 1 || f.H < 1) return "a state snapshot find without its kind / size";
                foreach (var n in s.NoDamage)
                    if (n == null || n.KindId <= 0) return "a state snapshot no-damage record without its kind";
                foreach (var x in s.Exits)
                    if (x == null || string.IsNullOrEmpty(x.Key)) return "a state snapshot exit without its key";
                foreach (var t in s.Tiles)
                    if (t == null || (t.Mark != "ore" && t.Mark != "water" && t.Mark != "farm")) return "state snapshot tile mark " + (t?.Mark ?? "(none)");
                foreach (var t in s.Things)
                {
                    if (t == null || (t.Object != "chest" && t.Object != "station")) return "state snapshot object " + (t?.Object ?? "(none)");
                    if (string.IsNullOrEmpty(t.KindName)) return "a state snapshot " + t.Object + " without its kind";
                }
                foreach (var z in s.Zones)
                    if (z == null || string.IsNullOrEmpty(z.At) || z.R < 1) return "a state snapshot avoid zone without place / radius";
                return null;
            case AIMemTalk tk:   // B11 review 중요-1
                return string.IsNullOrEmpty(tk.Member) || string.IsNullOrEmpty(tk.ChatPath) ? "a talk snapshot without member / chat file" : null;
            case AIMemCellsSync cs:
                if (string.IsNullOrEmpty(cs.Member) || cs.CoordSys == null) return "cells sync without member / coordinate system";
                if (cs.State != "seen" && cs.State != "visited") return "cells sync state " + (cs.State ?? "(none)");
                return cs.CellSize <= 0 || cs.Offset < 0 ? "cells sync with invalid cell size / offset" : null;
            case AIMemExpBackfill bf:
                return string.IsNullOrEmpty(bf.Member) || string.IsNullOrEmpty(bf.MemberDir) ? "exp backfill without member / folder" : null;
            case AIMemFind fd:   // 희귀 자연 채집물
                if (string.IsNullOrEmpty(fd.Member) || string.IsNullOrEmpty(fd.KindName) || fd.KindId <= 0) return "a find look without member / kind";
                if (fd.Aspect != "presence" && fd.Aspect != "absence") return "find aspect " + (fd.Aspect ?? "(none)");
                return fd.Aspect == "presence" && (fd.W < 1 || fd.H < 1) ? "a find seen without its size" : null;
            case AIMemUtterance u:
                if (string.IsNullOrEmpty(u.UtteranceId)) return "an utterance without its id";
                if (u.Role != "host" && u.Role != "member" && u.Role != "notice") return $"utterance {u.UtteranceId} role {u.Role ?? "(none)"}";
                foreach (var h in u.Audience)   // B5 (design v2 3.1a-3): an audience row that could only fail when applied
                {
                    if (h == null || string.IsNullOrEmpty(h.Member)) return $"utterance {u.UtteranceId}: an audience row without member";
                    if (h.Relation != "said" && h.Relation != "addressed" && h.Relation != "present") return $"utterance {u.UtteranceId}: audience relation {h.Relation ?? "(none)"}";
                }
                return null;
            default:
                return null;
        }
    }

    // A catalog package (stage C) before anything of it is written: the file the record names, with the bytes current.txt
    // named (SHA-256), in the format, under the record's id, with as many nodes and edges as it says and every node an
    // object, every edge [text, text, text, object?]. Anything else can never be imported: rejected (why). A version
    // imported before from the same bytes needs no import (text null: activation only); from other bytes: rejected (a
    // catalog version is immutable). A file that cannot be read for another reason (locked) throws: tried again (R1).
    // Fix 2026-11-16 (review-v2 '기록 단계 판 확인' 1): a package that reading again cannot help — missing (file, folder,
    // drive), no access (UnauthorizedAccessException: denied, or a folder by that name), a path that is not a path (too
    // long, bad characters, an unsupported form) — is rejected at once. Any other IOException (a sharing violation: another
    // program holds it) is tried again, but the same batch failing to read it CatalogReadTries times is rejected too (the
    // count lives on the batch: the connection is opened again between tries).
    public const int CatalogReadTries = 10;
    private string CheckCatalog(AIMemBatch b, AIMemCatalogImport c, out string text, out string warning)
    {
        text = null;
        warning = null;
        if (string.IsNullOrEmpty(c.CatalogId) || string.IsNullOrEmpty(c.PackagePath) || string.IsNullOrEmpty(c.Sha256)) return "catalog import without catalog id / package / sha256";
        byte[] bytes;
        try { bytes = File.ReadAllBytes(c.PackagePath); }
        catch (FileNotFoundException) { return "catalog package missing: " + c.PackagePath; }
        catch (DirectoryNotFoundException) { return "catalog package missing: " + c.PackagePath; }
        catch (DriveNotFoundException) { return "catalog package missing (no such drive): " + c.PackagePath; }
        catch (UnauthorizedAccessException e) { return $"catalog package cannot be read (access denied: {e.Message}): " + c.PackagePath; }
        catch (Exception e) when (e is PathTooLongException || e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException)
        { return $"catalog package path cannot be read ({e.GetType().Name}: {e.Message}): " + c.PackagePath; }
        catch (IOException e)
        {
            if (++b.ReadFailures >= CatalogReadTries) return $"catalog package could not be read in {b.ReadFailures} tries (last: {e.Message}): " + c.PackagePath;
            throw;
        }
        string sha = Sha256Hex(bytes);
        if (!string.Equals(sha, c.Sha256, StringComparison.OrdinalIgnoreCase)) return $"catalog package {c.CatalogId}: its bytes are not the ones current.txt names (sha256 {sha.Substring(0, 12)}…, named {c.Sha256.Substring(0, Math.Min(12, c.Sha256.Length))}…)";
        var have = _c.Rows("SELECT file_sha256, complete, app_version FROM catalog_versions WHERE catalog_id = ?", c.CatalogId);
        if (have.Count == 1)
        {
            if (!(string.Equals(have[0][0], sha, StringComparison.OrdinalIgnoreCase) && have[0][1] == "1")) return $"catalog {c.CatalogId} was imported before from other bytes (a catalog version is not changed)";
            warning = OtherGame(c, have[0][2]);
            return null;
        }
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        string t = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        if (_c.ScalarLong("SELECT json_valid(?)", 0, t) != 1) return $"catalog package {c.CatalogId} is not JSON";
        var m = _c.Rows(@"SELECT json_extract(?1, '$.format'), json_extract(?1, '$.catalog_id'), json_extract(?1, '$.counts.nodes'), json_extract(?1, '$.counts.edges'),
  json_type(?1, '$.nodes'), json_type(?1, '$.edges'), json_extract(?1, '$.data_hash'), json_extract(?1, '$.game.appVersion')", t)[0];
        if (m[0] != AIMemCatalogImport.Format) return $"catalog package {c.CatalogId}: format {m[0] ?? "(none)"}, not {AIMemCatalogImport.Format}";
        if (m[1] != c.CatalogId) return $"catalog package {c.CatalogId} says it is {m[1] ?? "(no id)"}";
        if (m[4] != "object" || m[5] != "array" || string.IsNullOrEmpty(m[6])) return $"catalog package {c.CatalogId}: no nodes object / edges array / data hash";
        long nodes = _c.ScalarLong("SELECT COUNT(*) FROM json_each(?, '$.nodes')", -1, t), edges = _c.ScalarLong("SELECT json_array_length(?, '$.edges')", -1, t);
        if (m[2] != nodes.ToString(CultureInfo.InvariantCulture) || m[3] != edges.ToString(CultureInfo.InvariantCulture)) return $"catalog package {c.CatalogId}: counts {m[2]}/{m[3]} do not match its {nodes} nodes / {edges} edges";
        long badNodes = _c.ScalarLong("SELECT COUNT(*) FROM json_each(?, '$.nodes') WHERE json_type(value) <> 'object' OR instr(key, ':') < 2 OR (key LIKE 'o:%' AND json_type(value, '$.id') IS NOT 'integer')", -1, t);
        long badEdges = _c.ScalarLong(@"SELECT COUNT(*) FROM json_each(?, '$.edges') WHERE json_type(value) <> 'array' OR json_type(value, '$[0]') IS NOT 'text' OR json_type(value, '$[1]') IS NOT 'text'
  OR json_type(value, '$[2]') IS NOT 'text' OR (json_array_length(value) > 3 AND json_type(value, '$[3]') NOT IN ('object', 'null'))", -1, t);
        if (badNodes != 0 || badEdges != 0) return $"catalog package {c.CatalogId}: {badNodes} malformed node(s), {badEdges} malformed edge(s)";
        warning = OtherGame(c, m[7]);
        text = t;
        return null;
    }

    private static string OtherGame(AIMemCatalogImport c, string packageVersion)
        => !string.IsNullOrEmpty(c.GameVersion) && !string.IsNullOrEmpty(packageVersion) && packageVersion != c.GameVersion
            ? $"MEMSQL: catalog {c.CatalogId} version mismatch warning: package {packageVersion}, game {c.GameVersion}" : null;

    public static string Sha256Hex(byte[] bytes)
    {
        using (var h = System.Security.Cryptography.SHA256.Create())
        {
            var d = h.ComputeHash(bytes); var sb = new StringBuilder(64);
            foreach (var x in d) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ close

    // end of the writer: the WAL folded back into the file (TRUNCATE), then closed
    public void Dispose() => Close();
    public void Close()
    {
        _cellsSyncCache.Clear();
        if (_c == null) return;
        try { _c.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); } catch { }
        _c.Close(); _c = null;
    }
    public bool IsOpen => _c != null && _c.IsOpen;
}
