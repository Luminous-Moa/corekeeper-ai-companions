// AIMemWriter — the one writer of a world's memory database (기억 통합 SQLite 단계 A, 2026-11-15; design
// work/2026-11/2026-11-15-기억통합설계/design.md 9.1–9.4; the form of Core/AIRecordWriter.cs: one background thread, a
// FIFO queue, notes for the main thread's Pump, Flush / Stop at leaving and shutdown).
// - The connection is opened, used and closed on the writer thread alone (AIMemDb). The main thread only builds
//   AIMemBatch values and posts them; it never waits for SQL except in Flush / Stop (leaving, shutdown).
// - Numbers (design 9.3): Accepted (the producer epoch's accepted number: Post), Completed (the last number whose attempt
//   ended, a failed attempt too), ContiguousOk (the last number committed with every one before it), Committed (the DB's
//   committed_sequence, the read boundary), FailedBatch / FailedError (the batch that failed and is being retried).
// - R1: a batch that fails (busy, disk, any error) stays at the head of the queue and is tried again, with the same id,
//   after RetryDelaysMs (the last delay repeats). Nothing after it is committed until it is: the DB's rows, projections and
//   committed_sequence stay at the last success (40 while 41 fails; 42 waits accepted). Its rows and the new watermark go
//   in one transaction, and the ACK (Acks / OnAck at Pump) is made only after the COMMIT.
// - A batch handed again whose id is committed already (an ACK lost: committed, then the process or writer died before the
//   ACK) gets the original ACK (Duplicate) and nothing is applied twice. The same id with other records: Conflict, nothing
//   applied. A batch whose references cannot be checked (AIMemDb.Check) is resolved as Rejected (its number used, no rows).
// - Restart: a new AIMemWriter is a new producer epoch (Epoch, a UUID) whose numbers start at 1 again; the DB's
//   committed_sequence goes on from the last committed value (never reused: a rolled-back batch used no number).
// - Open: a refused database (AIMemDbRefused: another world's, a newer schema, another generation, unfinished) turns this
//   writer off for good — every batch is dropped and counted, said once; the file is left as it is.
// - Sync (the tests): Post tries the queue at once on the calling thread; a failure leaves it queued (Drain tries again).
// - Review fixes (2026-11-15, impl-c.md 10): a failure to OPEN the database (busy, an I/O error — anything but a refusal)
//   takes the same path as a failed apply: counted, the head named in the status line, tried again after the delays, on
//   the same thread (no new thread, no line per post). SQLite not loadable at all (DllNotFound, EntryPointNotFound,
//   BadImageFormat) turns the writer off for this play like a refusal. An unexpected error of the writer loop itself
//   stops it for this play (DEAD, said once) instead of a new thread per post.
// - Rejected / conflicting batches are resolved, not successes: Commits counts applied batches only, ContiguousOk is
//   the last number with every one before it APPLIED (it stops below the first rejected one of the epoch), Resolved the
//   last number with every one before it applied or rejected; the status line says rejected / conflicts and the last
//   reason.
// - Fix 2026-11-16 (review-v2 '기록 단계 판 확인'): R1 is not for ever for an error that is not busy — the same head failing
//   that way GiveUpAttempts times over GiveUpMs turns the writer off for this play (GAVE UP, said once, queue dropped).
// - B0b (2026-11-23, 기억 SQLite 단계 B; design v1 12.1): OnClosedDirect tells each closing of the connection for good — Stop,
//   the writer thread ending on a fault of its loop (a thread abort at the game's exit is one), the test kill — with why, on
//   the thread that closed it and outside the lock; the mod writes it past its log queue (AIMemSql), so a closing that no
//   Stop made still leaves one line. Not for the reconnect after a failed apply.
// - B2 (2026-11-23, 기억 SQLite 단계 B; design work/2026-11/2026-11-16-기억조회이전/design-v2.md 3.1b, design-v3.md 2.2): a
//   failed apply is classified (Classify; result codes compared as Code & 0xff) so one batch that fails every time never
//   stops the world's database:
//     busy  — SQLITE_BUSY / LOCKED: tried again for ever, as before (another connection's lock ends);
//     data  — SQLITE_CONSTRAINT / MISMATCH / RANGE / TOOBIG, AIMemInvalid: tried once more; the same code again resolves
//             the head as REJECTED (AIMemDb.Reject: a small transaction, reason "apply:<code>:<message>") and the queue goes on;
//     environment — IOERR / FULL / CANTOPEN / READONLY / PERM, IOException, UnauthorizedAccessException: tried again until
//             the give-up below (GiveUpAttempts AND GiveUpMs) turns the writer off;
//     unknown — anything else: tried UnknownTries times (UnknownDelaysMs between, about 30 s); the same signature (code,
//             exception type, message start) that many times and a test write that goes through (AIMemDb.TestWrite) rejects
//             it; a failed test write is an environment failure (tried again, given up by the same rule). A head that fails
//             with the signature of the unknown failure rejected just before it is a fault of the writer or the file, not
//             of one batch: the writer is turned off instead of rejecting again.
//   Every failure that is not busy still counts for the give-up, so a failure that keeps changing its message cannot be
//   retried for ever. A rejection that cannot be written is a failure of the head like a failed apply (review S2: tried
//   again; busy for ever, else counted for the same give-up). 3a8e0803 changed on
//   purpose: a data or unknown failure used to be retried until the give-up turned the whole writer off (about 2 min).
// - B2 (design v2 3.1b '큐 넘침'): the queue is capped (QueueCap batches, QueueCapRecords records — the size estimate):
//   a post past it turns the writer off for this play (QUEUE FULL said once, the queue dropped and counted, the hooks
//   stop: Off); the reader then sees the database fall behind (stale).
// Unity-free (Tools/core-tests MemDbTests; monocheck MemDbCheck).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

// tests: thrown by AfterCommit to stand for a process that died after the COMMIT and before the ACK
public sealed class AIMemWriterKilled : Exception { public AIMemWriterKilled() : base("writer killed (test)") { } }

public sealed class AIMemWriter
{
    public readonly string Path, WorldId, Epoch;
    public readonly bool Sync;
    private readonly string _expectGeneration;
    private readonly object _gate = new object();
    private readonly LinkedList<AIMemBatch> _q = new LinkedList<AIMemBatch>();
    private readonly Queue<AIMemAck> _acks = new Queue<AIMemAck>();
    private readonly Queue<string> _notes = new Queue<string>();
    private AIMemDb _db;
    private Thread _thread;
    private bool _stop, _dead, _working;
    private long _accepted, _completed, _contiguous, _committed, _resolved, _firstRejected;
    private string _generation, _refused, _failedBatch, _failedError, _lastRejected;
    private int _failedAttempts, _hardAttempts;
    private readonly Stopwatch _hardSince = new Stopwatch();
    public int Dropped { get; private set; }
    public int Commits { get; private set; }
    public int Duplicates { get; private set; }
    public int Failures { get; private set; }
    public int Rejected { get; private set; }
    public int Conflicts { get; private set; }

    public int[] RetryDelaysMs = { 50, 200, 500, 1000, 2000, 5000 };
    public int BusyMs = 1000;
    public int BacklogWarn = 512;
    // Fix 2026-11-16 (review-v2 '기록 단계 판 확인' 2): the same head failing with an error that is not busy / locked (a
    // full disk, corruption found at write, write denied, a folder in the way) GiveUpAttempts times AND for GiveUpMs since
    // its first such failure turns the writer off for this play (said once, the queue dropped: no growth, no Flush wait).
    // Both, so neither a burst of fast retries nor a long pause between two tries (sleep, a stalled thread) ends it alone;
    // with RetryDelaysMs above, 30 tries take about 2 minutes, so the two meet. SQLITE_BUSY / LOCKED is never counted
    // (another program's lock ends: retried as before). A catalog package that cannot be read is rejected sooner (after
    // AIMemDb.CatalogReadTries, 10), so it never reaches this.
    public int GiveUpAttempts = 30;
    public int GiveUpMs = 120000;
    // B2 (3.1b): a data failure is rejected at its DataTries-th failure with the same code (2: one try again, to let a
    // chance pass); an unknown one at its UnknownTries-th with the same signature, after a test write; the waits between
    // the unknown tries (the last repeats). The queue cap: batches, and records as the estimate of its size (a water
    // update tick is a few hundred records; 400,000 records is some tens of MB of values)
    public int DataTries = 2;
    public int UnknownTries = 5;
    public int[] UnknownDelaysMs = { 1000, 3000, 8000, 18000 };
    // chatinc (memsql 읽기 기본 켬 준비 2.5): the talk part's chunk (AIMemDb.TalkChunkLines / TalkChunkBytes; tests make it small)
    public int TalkChunkLines = AIMemDb.TalkChunkLinesDefault;
    public long TalkChunkBytes = AIMemDb.TalkChunkBytesDefault;
    public int CellsChunkSize = AIMemDb.CellsChunkDefault;
    public int BackfillChunkLines = AIMemDb.BackfillChunkDefault;
    public int QueueCap = 20000;
    public long QueueCapRecords = 400000;
    private long _queuedRecords;
    private string _sig, _lastRejectSig;   // the failing head's last failure signature (and how often in a row); the unknown failure rejected last
    private int _sigN;
    public Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    // tests: inside the transaction before COMMIT (a throw: the batch fails and is retried); after the COMMIT before the ACK
    // (AIMemWriterKilled: the writer dies there, as a process would)
    public Action<AIMemBatch> BeforeCommit, AfterCommit;
    // tests (B2): before the test write of an unknown failure — a non-null answer stands for a test write that failed (why)
    public Func<string> TestWriteFault;
    // tests (B2 review S2): just before the rejection is written (a throw stands for a write that failed)
    public Action<AIMemBatch> BeforeReject;
    public Action<AIMemAck> OnAck;   // at Pump (main thread), or at once in sync mode
    public Action<string> OnNote;    // sync mode: notes go here at once
    // B0b: the connection closed for good: "stop", "dead: <exception>" (the loop's fault: an abort too), "killed (test)".
    // On the closing thread, outside the lock; a throw is ignored
    public Action<string> OnClosedDirect;
    private string _deadWhy;

    public AIMemWriter(string path, string worldId, bool sync = false, string expectGeneration = null)
    {
        Path = path; WorldId = worldId; Sync = sync; _expectGeneration = expectGeneration;
        Epoch = Guid.NewGuid().ToString("N");
    }

    public long Accepted { get { lock (_gate) return _accepted; } }
    public long Completed { get { lock (_gate) return _completed; } }
    public long ContiguousOk { get { lock (_gate) return _contiguous; } }
    public long Resolved { get { lock (_gate) return _resolved; } }          // every number up to it applied or rejected
    public long FirstRejected { get { lock (_gate) return _firstRejected; } } // this epoch's first rejected number (0: none)
    public string LastRejected { get { lock (_gate) return _lastRejected; } }
    public long Committed { get { lock (_gate) return _committed; } }
    public int Queued { get { lock (_gate) return _q.Count; } }
    public string Generation { get { lock (_gate) return _generation; } }
    public string Refused { get { lock (_gate) return _refused; } }
    public string FailedBatch { get { lock (_gate) return _failedBatch; } }
    public string FailedError { get { lock (_gate) return _failedError; } }
    public int FailedAttempts { get { lock (_gate) return _failedAttempts; } }
    public bool Dead { get { lock (_gate) return _dead; } }
    // refused, SQLite not loadable, or dead: nothing will be written this play (read without the lock: the feed's guard)
    public bool Off => _offV;
    private volatile bool _offV;
    public bool Running { get { lock (_gate) return _thread != null; } }

    // "accepted 42, completed 41, contiguous 40, committed 40, queued 2, failing 41(…) x3"
    public string StatusLine()
    {
        lock (_gate)
            return $"epoch {Epoch.Substring(0, 8)} accepted {_accepted}, completed {_completed}, contiguous {_contiguous}, resolved {_resolved}, committed {_committed}, queued {_q.Count}"
                + (Failures > 0 ? $", failures {Failures}" : "")
                + (_failedBatch != null ? $", FAILING {_failedBatch} x{_failedAttempts} ({_failedError})" : "")
                + (Rejected > 0 ? $", REJECTED {Rejected} (first #{_firstRejected}; last: {_lastRejected})" : "") + (Conflicts > 0 ? $", CONFLICTS {Conflicts}" : "")
                + (_refused != null ? $", REFUSED ({_refused})" : "") + (Dropped > 0 ? $", dropped {Dropped}" : "") + (_dead ? ", DEAD" : "");
    }

    // ------------------------------------------------------------------ posting (main thread)

    // The accepted number in this epoch (0: dropped — the writer is refused, stopped or dead). A batch posted again (a
    // resubmission) keeps its first epoch and number.
    public long Post(AIMemBatch b)
    {
        if (b == null) return 0;
        lock (_gate)
        {
            if (_refused != null || _dead || _stop) { Dropped++; return 0; }
            if (_q.Count >= QueueCap || _queuedRecords + b.Records.Count > QueueCapRecords)
            {
                // B2 (3.1b '큐 넘침'): off for this play, said once; the queue dropped (a head being applied right now still
                // ends: its commit is kept, nothing after it is written)
                // the head being applied now is not counted here: it commits (kept) or fails (then counted, Step)
                int lost = _q.Count + 1 - (_working && _q.Count > 0 ? 1 : 0); long recs = _queuedRecords + b.Records.Count; string status = StatusLineLocked();
                _refused = $"queue full ({_q.Count} batches, {_queuedRecords} records waiting; cap {QueueCap} / {QueueCapRecords})";
                _offV = true; Dropped += lost; _q.Clear(); _queuedRecords = 0;
                NoteLocked($"MEMSQL: QUEUE FULL: {lost} batch(es) ({recs} records) waiting past the cap ({QueueCap} batches / {QueueCapRecords} records): the memory database is off this play; they are dropped, nothing more is written ({status}{(_failedBatch != null ? ", failing " + _failedBatch + " (" + _failedError + ")" : "")})");
                Monitor.PulseAll(_gate);
                return 0;
            }
            if (b.Epoch == null) { b.Epoch = Epoch; b.SourceSeq = ++_accepted; }
            _q.AddLast(b); _queuedRecords += b.Records.Count;
            if (_q.Count == BacklogWarn) NoteLocked($"MEMSQL: queue backed up: {_q.Count} waiting ({StatusLineLocked()})");
            if (!Sync) { StartLocked(); Monitor.PulseAll(_gate); }
        }
        if (Sync) Drain();
        return b.SourceSeq;
    }

    private string StatusLineLocked() => $"committed {_committed}, contiguous {_contiguous}, resolved {_resolved}, accepted {_accepted}" + (Failures > 0 ? $", failures {Failures}" : "") + (Rejected > 0 ? $", rejected {Rejected}" : "");

    private void StartLocked()
    {
        if (_thread != null || _dead || _stop) return;   // B0b review S2: a stopped writer is never started again
        _thread = new Thread(Run) { IsBackground = true, Name = "AIMemWriter" };
        _thread.Start();
    }

    // ------------------------------------------------------------------ the writer

    private void Run()
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    while (_q.Count == 0 || _working) { if (_stop) return; Monitor.Wait(_gate); }
                }
                int wait = Step();
                if (wait == -2) return;   // killed (test)
                if (wait > 0) lock (_gate) { if (!_stop) Monitor.Wait(_gate, wait); else if (_failedBatch != null) return; }
            }
        }
        catch (Exception e)
        {
            // a fault of the loop itself (not a failed batch: those are retried in Step): off for this play, said once
            lock (_gate) { _dead = true; _offV = true; _deadWhy = e.GetType().Name + ": " + e.Message; Dropped += _q.Count; _q.Clear(); _queuedRecords = 0; NoteLocked($"MEMSQL: the writer stopped for this play ({e.GetType().Name}: {e.Message}); {StatusLineLocked()}"); }
        }
        finally
        {
            string closed = null;
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                if (_stop || _dead) closed = CloseDb(_dead ? "dead: " + (_deadWhy ?? "?") : "stop");
                Monitor.PulseAll(_gate);
            }
            Closed(closed);
        }
    }

    // sync mode: the queue on this thread until it is empty or its head fails
    public void Drain()
    {
        while (true)
        {
            lock (_gate) if (_q.Count == 0 || _dead || _refused != null || _stop) return;
            int w = Step();
            if (w != 0) return;
        }
    }

    // The head of the queue once. 0: done (or nothing to do), > 0: failed, wait that long, -2: killed.
    private int Step()
    {
        AIMemBatch head;
        lock (_gate) { if (_q.Count == 0) return 0; head = _q.First.Value; _working = true; }
        try
        {
            if (_db == null || !_db.IsOpen)
            {
                AIMemDb db;
                try { db = AIMemDb.Open(Path, WorldId, _generation ?? _expectGeneration, BusyMs); }
                catch (AIMemDbRefused r) { TurnOff($"{Short(Path)} refused: {r.Message}. Nothing is written to it this play (the file is left as it is)", r.Message); return 0; }
                catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is BadImageFormatException)
                { TurnOff($"SQLite cannot be loaded ({e.GetType().Name}: {e.Message}): the memory database is off this play", "SQLite not loadable: " + e.Message); return 0; }
                catch (Exception e) { return Failed(head, e, "open"); }   // busy, an I/O error: tried again like a failed apply
                db.BeforeCommit = b => BeforeCommit?.Invoke(b);
                db.TalkChunkLines = TalkChunkLines; db.TalkChunkBytes = TalkChunkBytes;
                db.CellsChunkSize = CellsChunkSize; db.BackfillChunkLines = BackfillChunkLines;
                lock (_gate)
                {
                    _db = db; _generation = db.GenerationId; _committed = db.Committed;
                    NoteLocked($"MEMSQL: {(db.Created ? "created" : "opened")} {Short(Path)} (world {WorldId}, generation {db.GenerationId.Substring(0, 8)}, schema {AIMemDb.SchemaVersion}, committed {db.Committed}, sqlite {AISqliteNative.Version()})");
                }
            }
            AIMemDb.Result res;
            try { res = _db.Apply(head, Clock()); }
            catch (Exception e)
            {
                // the queue was dropped while it was applied (QUEUE FULL): not tried again, counted as dropped
                lock (_gate) if (_q.First == null || !ReferenceEquals(_q.First.Value, head)) { Dropped++; Failures++; return 0; }
                int wait = Failed(head, e, "apply", out string reject, out bool probe);
                string sig = Signature(e);
                if (probe)
                {
                    // unknown, UnknownTries times the same: rejected only when the database still takes a write
                    string cannot = TestWriteFault?.Invoke() ?? _db.TestWrite();
                    if (cannot == null) reject = Reason(e) + $" (failed {UnknownTries} times the same way; a test write went through)";
                    else { Note($"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}) keeps failing ({e.GetType().Name}) and the database takes no test write ({cannot}): an environment failure, tried again"); wait = Delay(UnknownDelaysMs, UnknownTries); }
                }
                if (reject == null)
                {
                    // a connection that may be broken (not a busy database) is opened again before the next try
                    if (!(e is AISqliteException se && se.Busy)) { try { _db.Close(); } catch { } }
                    return wait;
                }
                try { BeforeReject?.Invoke(head); res = _db.Reject(head, Clock(), reject); }
                catch (Exception re)
                {
                    // B2 review S2: the rejection could not be written — one rule with a failed apply: the head stays, tried
                    // again (its apply fails again and is rejected again at once: the failure count of its class is kept),
                    // busy for ever, any other failure counted for the give-up (GiveUpAttempts AND GiveUpMs, then off)
                    Note($"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}) could not be resolved as rejected ({re.GetType().Name}: {re.Message}; it failed with {reject}): tried again");
                    int w2 = Failed(head, re, "reject");
                    if (!(re is AISqliteException rb && rb.Busy)) { try { _db.Close(); } catch { } }
                    return w2;
                }
                lock (_gate) _lastRejectSig = Classify(e) == FailClass.Unknown ? sig : null;
            }
            try { AfterCommit?.Invoke(head); }
            catch (AIMemWriterKilled)
            {
                string closed;
                lock (_gate) { _dead = true; _offV = true; _working = false; closed = CloseDb("killed (test)", abrupt: true); }
                Closed(closed);
                return -2;
            }
            var ack = new AIMemAck { BatchId = head.Id, Epoch = head.Epoch, SourceSeq = head.SourceSeq, Member = head.Member, Kind = head.Kind, Committed = res.Committed, Duplicate = res.Duplicate, Conflict = res.Conflict, Rejected = res.Rejected, More = res.More, NextOffset = res.NextOffset };
            lock (_gate)
            {
                if (res.Note != null) NoteLocked(res.Note);   // chatinc: what the talk part read
                // the queue may have been dropped meanwhile (QUEUE FULL from a post): the head is not there any more
                if (_q.First != null && ReferenceEquals(_q.First.Value, head)) { _q.RemoveFirst(); _queuedRecords -= head.Records.Count; }
                if (_failedBatch == head.Id)
                {
                    NoteLocked(res.Rejected == null ? $"MEMSQL: batch {head.Id} committed after {_failedAttempts} failed attempt(s) (sequence {res.Committed})"
                        : $"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}) given up after {_failedAttempts} failed attempt(s): resolved as rejected, the batches after it go on (sequence {res.Committed})");
                    _failedBatch = null; _failedError = null; _failedAttempts = 0; _hardAttempts = 0; _hardSince.Reset(); _sig = null; _sigN = 0;
                }
                if (res.Rejected == null && !res.Conflict) _lastRejectSig = null;   // a commit after it: the next unknown failure is again one batch's
                // applied: its rows are there (a duplicate: they were, by the first commit). Rejected / conflict: resolved
                // without this batch's rows — not a success (ContiguousOk stops below it)
                bool applied = res.Rejected == null && !res.Conflict;
                if (res.Conflict) { Conflicts++; NoteLocked($"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}) came again with other records; the committed one stands (sequence {res.Committed})"); }
                else if (res.Duplicate) Duplicates++;
                else if (res.Rejected == null) Commits++;
                if (!res.Conflict && !res.Duplicate && res.Committed > _committed) _committed = res.Committed;
                if (res.Rejected != null)
                {
                    Rejected++; _lastRejected = res.Rejected;
                    if (head.Epoch == Epoch && _firstRejected == 0) _firstRejected = head.SourceSeq;
                    NoteLocked($"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}{(head.Member != null ? " " + head.Member : "")}) rejected ({res.Rejected}); resolved with no rows at sequence {res.Committed}");
                }
                if (head.Epoch == Epoch)
                {
                    if (head.SourceSeq > _completed) _completed = head.SourceSeq;
                    if (head.SourceSeq > _resolved) _resolved = head.SourceSeq;
                    if (applied && _firstRejected == 0 && Conflicts == 0 && head.SourceSeq > _contiguous) _contiguous = head.SourceSeq;
                }
                if (Sync) { var cb = OnAck; if (cb != null) try { cb(ack); } catch { } }
                else _acks.Enqueue(ack);
                Monitor.PulseAll(_gate);
            }
            return 0;
        }
        finally { lock (_gate) { _working = false; Monitor.PulseAll(_gate); } }
    }

    // B2 (3.1b): what a failure is. Result codes as their base code (Code & 0xff: 787 SQLITE_CONSTRAINT_FOREIGNKEY is 19)
    public enum FailClass { Busy, Data, Environment, Unknown }
    public static FailClass Classify(Exception e)
    {
        if (e is AISqliteException se)
        {
            switch (se.Code & 0xff)
            {
                case 5: case 6: return FailClass.Busy;                                   // BUSY, LOCKED
                case 19: case 20: case 25: case 18: return FailClass.Data;               // CONSTRAINT, MISMATCH, RANGE, TOOBIG
                case 10: case 13: case 14: case 8: case 3: return FailClass.Environment; // IOERR, FULL, CANTOPEN, READONLY, PERM
                default: return FailClass.Unknown;
            }
        }
        if (e is AIMemInvalid) return FailClass.Data;
        if (e is IOException || e is UnauthorizedAccessException) return FailClass.Environment;
        return FailClass.Unknown;
    }

    // the same failure again: a data failure by its code (AIMemInvalid by its words), any other by code, type and the start
    // of its message
    private static string Signature(Exception e)
    {
        string code = e is AISqliteException se ? (se.Code & 0xff).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        if (Classify(e) == FailClass.Data) return "data|" + (e is AIMemInvalid ? e.Message : code);
        string m = e.Message ?? "";
        return code + "|" + e.GetType().Name + "|" + (m.Length > 120 ? m.Substring(0, 120) : m);
    }

    // write_batches.reason of a batch rejected after it failed: "apply:<code>:<message start>" (code: the base result code,
    // else the exception's type)
    private static string Reason(Exception e)
    {
        string code = e is AISqliteException se ? (se.Code & 0xff).ToString(System.Globalization.CultureInfo.InvariantCulture) : e.GetType().Name;
        string m = e.Message ?? "";
        return "apply:" + code + ":" + (m.Length > 200 ? m.Substring(0, 200) : m);
    }

    private static int Delay(int[] d, int n) => d == null || d.Length == 0 ? 1000 : Math.Max(1, d[Math.Min(Math.Max(n, 1) - 1, d.Length - 1)]);

    private int Failed(AIMemBatch head, Exception e, string phase) => Failed(head, e, phase, out _, out _);

    // a failed open or apply of the head: counted, named in the status line (said once per batch), tried again after the
    // delays with the same id (R1). Returns the delay (0: given up, the writer is off — GiveUpAttempts — or: reject / probe).
    // B2 (3.1b), apply only: reject = the reason to resolve the head as rejected now (a data failure, the same code again);
    // probe = an unknown failure the same way UnknownTries times (Step makes the test write, then rejects); an unknown
    // failure of a new head with the signature rejected just before it turns the writer off (a fault, not a batch).
    private int Failed(AIMemBatch head, Exception e, string phase, out string reject, out bool probe)
    {
        reject = null; probe = false;
        int n;
        var cls = Classify(e);
        bool busy = cls == FailClass.Busy;
        string sig = Signature(e);
        lock (_gate)
        {
            Failures++;
            bool again = _failedBatch == head.Id;
            if (!again) { _hardAttempts = 0; _hardSince.Reset(); _sig = null; _sigN = 0; }
            n = again ? ++_failedAttempts : (_failedAttempts = 1);
            if (!again) NoteLocked($"MEMSQL: batch {head.Id} (#{head.SourceSeq} {head.Kind}) failed at {phase} ({e.GetType().Name}: {e.Message}); retried with the same id, nothing after it is committed until it is ({StatusLineLocked()}, queued {_q.Count})");
            _failedBatch = head.Id; _failedError = phase + ": " + e.Message;
            if (head.Epoch == Epoch && head.SourceSeq > _completed) _completed = head.SourceSeq;
            if (phase != "reject") { _sigN = _sig == sig ? _sigN + 1 : 1; _sig = sig; }   // a failed rejection keeps the apply's count
            if (phase == "apply" && cls == FailClass.Unknown && !again && _lastRejectSig == sig)
            {
                string status = StatusLineLocked(); int lost = _q.Count;
                _failedBatch = null; _failedError = null; _failedAttempts = 0; _hardAttempts = 0; _hardSince.Reset(); _sig = null; _sigN = 0;
                TurnOff($"GAVE UP: batch {head.Id} (#{head.SourceSeq} {head.Kind}) fails the way the batch rejected just before it did ({e.GetType().Name}: {e.Message}): a fault of the writer or the file, not of one batch — "
                    + $"the memory database is off this play; {lost} queued batch(es) dropped, nothing more is written ({status})",
                    $"the same unknown failure on the next batch after a rejection: {e.Message}");
                return 0;
            }
            if (!busy)
            {
                if (_hardAttempts++ == 0) _hardSince.Restart();
                if (_hardAttempts >= GiveUpAttempts && _hardSince.ElapsedMilliseconds >= GiveUpMs)
                {
                    long secs = _hardSince.ElapsedMilliseconds / 1000; int lost = _q.Count, hard = _hardAttempts;
                    string status = StatusLineLocked();
                    _failedBatch = null; _failedError = null; _failedAttempts = 0; _hardAttempts = 0; _hardSince.Reset(); _sig = null; _sigN = 0;
                    TurnOff($"GAVE UP: batch {head.Id} (#{head.SourceSeq} {head.Kind}) failed {n} times ({hard} not busy, over {secs} s; last at {phase}: {e.GetType().Name}: {e.Message}): "
                        + $"the memory database is off this play; {lost} queued batch(es) dropped, nothing more is written ({status})",
                        $"gave up after {n} failed attempts at {phase}: {e.Message}");
                    return 0;
                }
            }
            // after the count above (a failed test write after the probe is an environment failure: counted like one)
            if (phase == "apply" && cls == FailClass.Data && _sigN >= DataTries) { reject = Reason(e); return 0; }
            if (phase == "apply" && cls == FailClass.Unknown && _sigN >= UnknownTries) { probe = true; return 0; }
            if (phase == "apply" && cls == FailClass.Unknown) return Delay(UnknownDelaysMs, _sigN);
        }
        return Delay(RetryDelaysMs, n);
    }

    // refused / SQLite not loadable: nothing more this play (the queue dropped, counted, said once)
    private void TurnOff(string note, string why)
    {
        lock (_gate) { _refused = why; _offV = true; Dropped += _q.Count; _q.Clear(); _queuedRecords = 0; NoteLocked("MEMSQL: " + note); }
    }

    // the connection closed (normally: WAL checkpoint TRUNCATE, then close); returns why when there was one to close (for
    // Closed, called after the lock is left), null when none was open
    private string CloseDb(string why, bool abrupt = false)
    {
        var db = _db; _db = null;
        if (db == null) return null;
        try { if (abrupt) db.Connection?.Close(); else db.Close(); } catch { }
        return why;
    }

    private void Closed(string why)
    {
        if (why == null) return;
        var cb = OnClosedDirect;
        if (cb != null) try { cb(why); } catch { }
    }

    private static string Short(string p) { try { return System.IO.Path.Combine(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(p)) ?? "", System.IO.Path.GetFileName(p)); } catch { return p; } }

    private void Note(string m) { lock (_gate) NoteLocked(m); }
    private void NoteLocked(string m)
    {
        if (Sync) { try { OnNote?.Invoke(m); } catch { } return; }
        if (_notes.Count < 64) _notes.Enqueue(m);
    }

    // Main thread, once a frame: ACKs (OnAck, then onAck) and the notes
    public void Pump(Action<string> log, Action<AIMemAck> onAck = null)
    {
        while (true)
        {
            AIMemAck a; bool have = false; string n = null;
            lock (_gate)
            {
                if (_acks.Count > 0) { a = _acks.Dequeue(); have = true; }
                else { a = default; if (_notes.Count > 0) n = _notes.Dequeue(); }
            }
            if (have) { try { OnAck?.Invoke(a); onAck?.Invoke(a); } catch { } continue; }
            if (n == null) return;
            try { log?.Invoke(n); } catch { }
        }
    }

    // ------------------------------------------------------------------ waiting (leaving, shutdown, tests)

    // Until the queue is empty (everything committed / resolved); false when the time ran out (a failing head keeps it)
    public bool Flush(int timeoutMs = -1)
    {
        if (Sync) { Drain(); return Queued == 0; }
        var sw = Stopwatch.StartNew();
        lock (_gate)
        {
            while (_q.Count > 0 || _working)
            {
                if (_dead || _refused != null) return _q.Count == 0;
                if (_thread == null && _stop) return _q.Count == 0;   // B0b review S2: stopped and its thread ended: nothing more is written
                if (_thread == null) StartLocked();
                long left = timeoutMs < 0 ? 1000 : timeoutMs - sw.ElapsedMilliseconds;
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Min(1000, left));
            }
            return true;
        }
    }

    // Until the DB's committed boundary reaches seq (tests)
    public bool WaitCommitted(long seq, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        lock (_gate)
            while (_committed < seq)
            {
                long left = timeoutMs - sw.ElapsedMilliseconds;
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Min(200, left));
            }
        return true;
    }

    // Leaving for good (world change, mod shutdown): what is queued is written (at most timeoutMs), then the thread ends and
    // the connection is checkpointed (TRUNCATE) and closed. A failing head that is still failing then is lost with the queue
    // after it (said): the uncommitted tail of a process is not durable (design 9.4).
    // B0b review (2026-11-23): S2 — once stopped and its thread ended, what is left is dropped (counted in Dropped) and nothing
    // starts the thread again: a second Stop or a Flush after it writes nothing and says no second closing. S1 — joinMs:
    // how long to wait for the thread to end (the game's exit gives a short one: its records were flushed just before).
    // When the thread is still running after it (a slow apply), Running stays true; it closes and says so when it ends.
    public bool Stop(int timeoutMs = 3000, int joinMs = 1000)
    {
        bool ok = Flush(timeoutMs);
        Thread t;
        int lost;
        lock (_gate)
        {
            _stop = true; t = _thread; lost = _q.Count;
            if (lost > 0) NoteLocked($"MEMSQL: stopping with {lost} batch(es) not committed ({StatusLineLocked()}{(_failedBatch != null ? ", failing " + _failedBatch : "")}); they are lost");
            Monitor.PulseAll(_gate);
        }
        if (t != null) t.Join(Math.Max(0, joinMs));
        string closed = null;
        lock (_gate) { if (_thread == null) { Dropped += _q.Count; _q.Clear(); _queuedRecords = 0; closed = CloseDb("stop"); } }
        Closed(closed);
        return ok;
    }
}
