// AIRecordWriter — the record files of the AI characters (events.jsonl, goals.jsonl, exp_state.json, memory.json,
// known.json, travel-memory.json) written off the main thread (2026-11-13 기록쓰기분리; investigation
// work/2026-11/2026-11-12-hitch-play/bg-writer.md, report work/2026-11/2026-11-13-기록쓰기분리/impl-1.md). The 4-AI play
// of 2026-11-12 had 50–450 ms frames whose time was the synchronous AppendAllText / WriteAllText / File.Replace of
// ExpRecorder.End and SaveState (HITCH sections exp, goals.check).
//
// - One writer thread, one FIFO queue for every file of every character: the order the main thread posted is the order
//   on disk (events -> goals -> state of one goal end; a report's goal end before what follows it). Nothing is merged
//   but a whole-file replace that a newer replace of the same file overtakes while both wait: the older one is not
//   written (its newer one keeps its own, later place in the queue, so it still lands after everything posted before it).
//   구현 2 (review 3): never one posted at or before a report's barrier (Barrier): the report's moment is on disk.
// - What comes here is a string, or a function over a snapshot of the owner's data that makes the string or writes the
//   text straight into the file; the game's state is read on the main thread only, and the dirty flag is
//   cleared when the snapshot is taken; a write that fails for good hands its path back (onFailed, on the main thread at
//   Pump) so the owner raises the flag again (구현 2, review 1-2).
// - Append (with the events.jsonl rotation done here, after the append, like ExpRecorder.Event did) and Replace
//   (tmp -> File.Replace with an optional .bak; a file that does not exist yet is moved in).
// - 구현 2 (review 1-2): an IO error (a sharing violation: antivirus, backup, sync tools) is retried on the writer after
//   RetryDelaysMs. The original file is never deleted before the new one is in place: File.Replace only; the move-aside
//   swap (original -> .old, tmp -> original, .old put back if that fails) only when the runtime has no File.Replace
//   (NotSupportedException). A file that still fails stays as it was on disk (tmp left), said in the notes.
// - Every post has a sequence number. Posted / Done / IsDone(seq) let the caller wait without blocking (AIPlanner holds
//   a built report until Done reaches its Barrier(): the bridge reads the goal end the report speaks of,
//   select-retrieve.mjs orderInGraph). A failed write still counts as done (retries over); FailedBetween tells the
//   report which writes before it failed. Wait / WaitPath / WaitUnder block (rare: a load, a first read, leaving); after
//   one wait ran out, the next ones within ShortWaitWindowSecs wait at most ShortWaitMs (no multi-second stalls in a row).
// - Never throws on the writer: a failure is counted and said in the notes; the writer goes on with the next item.
//   A writer thread that dies anyway (구현 2, review 4) finishes the item it held, is started again (MaxRestarts), and
//   after that the writes run on the posting thread (said once).
//   Notes and callbacks (a rotation, a failure) are kept for Pump on the main thread (the mod's log is main-thread only).
// - Sync (Inline, the tests, exp-sim): the same code runs on the calling thread at once; notes go to OnNote.
// Unity-free (Tools/core-tests RecWriterTests).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

public sealed class AIRecordWriter
{
    public static readonly Encoding Utf8 = new UTF8Encoding(false);
    // synchronous, for the tests and every ExpRecorder the mod does not give the shared writer
    public static readonly AIRecordWriter Inline = new AIRecordWriter(true);
    private static readonly object _sharedGate = new object();
    private static AIRecordWriter _shared;
    // the mod's writer (one thread for every character)
    public static AIRecordWriter Shared { get { lock (_sharedGate) return _shared ?? (_shared = new AIRecordWriter(false)); } }

    private const int KAppend = 0, KReplace = 1;
    private sealed class Op
    {
        public long Seq; public int Kind; public string Path, Text, Bak, RotateTo; public Func<string> TextFn; public Func<TextWriter, long> Write; public long RotateBytes; public Encoding Enc;
        public bool Skip; public Action<string> OnRotated, OnFailed; public Action Done;
    }

    public readonly bool Sync;
    private readonly object _gate = new object();
    private readonly object _io = new object();   // sync / degraded mode: one write at a time
    private readonly Queue<Op> _q = new Queue<Op>();
    private readonly Dictionary<string, Op> _latestReplace = new Dictionary<string, Op>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lastSeqOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string msg, Action<string> cb)> _notes = new Queue<(string, Action<string>)>();
    private readonly List<(long seq, string path)> _failed = new List<(long, string)>();   // the last failures (FailedBetween)
    private long _posted, _done, _barrier;
    private Thread _thread;
    private bool _stop, _degraded;
    private int _restarts;
    private long _lastTimeout = long.MinValue / 2;
    // limits of the notes (Debug.Log itself stalls the frame: a few lines at most)
    public double SlowMs = 200;          // a write longer than this is said (at most one line per SlowEverySecs)
    public double SlowEverySecs = 10;
    public int BacklogWarn = 256;        // a queue longer than this is said (at most one line per BacklogEverySecs)
    public double BacklogEverySecs = 30;
    public int MaxFailureNotes = 20;
    // 구현 2: the waits before the retries of an IO error (about 0.75 s in all), the short wait after a wait ran out, and
    // how often a dead writer thread is started again before the writes go to the posting thread
    public int[] RetryDelaysMs = { 50, 200, 500 };
    public int ShortWaitMs = 200;
    public double ShortWaitWindowSecs = 30;
    public int MaxRestarts = 3;
    // 구현 3 (review R3): a file whose writes failed BreakAfter times in a row (after their retries) is written without
    // retries for BreakSecs (a file locked for a long time must not cost 0.75 s per write and back the queue up); said
    // once per file
    public int BreakAfter = 2;
    public double BreakSecs = 30;
    // tests: runs on the writer before each item (a test holds the writer with it); before a tmp is swapped in; on each
    // item taken off the queue outside the item's own guard (a test kills the thread with it); a runtime without
    // File.Replace. Sync mode: where the notes go.
    public Action<string, string> BeforeWrite;   // (path, text; "" when the text is written straight into the file)
    public Action<string> BeforeSwap;            // (tmp path)
    public Action OnDequeue;
    public bool NoReplaceForTests;
    public Action<string> OnNote;
    // waitdiag (2026-11-14, wait-frames.md 5절 5): after each post, on the posting thread, the ms it took to enter the lock
    // (_gate; in sync mode _io). The mod times it as the frame profiler's rec.post (AIRecords.Writer).
    public Action<double> OnPostLock;

    // totals and the PERF window (WindowLine)
    public int Writes { get; private set; }
    public int Skipped { get; private set; }
    public int Failures { get; private set; }
    public int Fallbacks { get; private set; }
    public int Retries { get; private set; }
    public int Restarts { get { lock (_gate) return _restarts; } }
    public bool Degraded { get { lock (_gate) return _degraded; } }
    private int _wWrites, _wSkipped, _wFailed, _wQueueMax, _wRetries; private long _wBytes; private double _wMs, _wMaxMs; private string _wMaxFile = "";
    // the writer's time per kind of work (answer-stall.md 7: the names the main thread had before; on the writer now):
    // exp.event (events.jsonl append + rotation), exp.goals (goals.jsonl append or rewrite), exp.state.write /
    // exp.state.swap (exp_state.json tmp, File.Replace), mem.write / mem.swap (memory.json, known.json, travel-memory.json)
    public static readonly string[] Kinds = { "exp.event", "exp.goals", "exp.state.write", "exp.state.swap", "mem.write", "mem.swap" };
    private readonly int[] _kN = new int[6]; private readonly double[] _kSum = new double[6], _kMax = new double[6];
    // the main thread's waits for the writer in the window: blocking waits (a load, a first read, leaving) and reports
    // held until their goal end was written (AIPlanner, CountHold)
    private int _wWaits, _wHolds; private double _wWaitMs, _wWaitMax, _wHoldMs, _wHoldMax;
    private long _lastSlowNote = long.MinValue / 2, _lastBacklogNote = long.MinValue / 2; private int _slowUnsaid, _failNotes;
    private bool _fallbackSaid, _deathSaid;
    private readonly Dictionary<string, (int fails, long until)> _breaker = new Dictionary<string, (int, long)>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _breakSaid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public int BreakerSkips { get; private set; }

    public AIRecordWriter(bool sync) { Sync = sync; }

    public long Posted { get { lock (_gate) return _posted; } }
    public long Done { get { lock (_gate) return _done; } }
    public int Queued { get { lock (_gate) return _q.Count; } }
    public bool IsDone(long seq) { lock (_gate) return _done >= seq; }

    // AIPlanner.Report: the number a built report waits for; no whole-file replace posted up to it is overtaken any more,
    // so what the files held at the report's moment is on disk when Done reaches it (review 3)
    public long Barrier() { lock (_gate) { _barrier = _posted; return _posted; } }

    // The files of the writes numbered (after, upTo] that failed for good ("member/file, …"; null: none). The report
    // gate says them (the report then goes out without them, review 2).
    public string FailedBetween(long after, long upTo)
    {
        lock (_gate)
        {
            List<string> l = null;
            foreach (var f in _failed) if (f.seq > after && f.seq <= upTo) { if (l == null) l = new List<string>(); if (!l.Contains(f.path)) l.Add(f.path); }
            return l == null ? null : string.Join(", ", l);
        }
    }

    // ------------------------------------------------------------------ posting (main thread)

    // Appends text to path. rotateBytes > 0 with rotateTo: after the append, a file longer than rotateBytes is moved to
    // rotateTo and onRotated gets the line to log (on the main thread, at Pump; at once in sync mode). onFailed: the
    // path, when the append failed for good.
    public long Append(string path, string text, Encoding enc = null, long rotateBytes = 0, string rotateTo = null, Action<string> onRotated = null, Action<string> onFailed = null)
        => Post(new Op { Kind = KAppend, Path = path, Text = text ?? "", Enc = enc ?? Utf8, RotateBytes = rotateBytes, RotateTo = rotateTo, OnRotated = onRotated, OnFailed = onFailed });

    // The whole file: written to path.tmp and swapped in (bak: the previous file is kept there; null: not kept).
    // onFailed: the path, when it could not be written (the owner marks its data dirty again).
    public long Replace(string path, string text, Encoding enc = null, string bak = null, Action<string> onFailed = null)
        => Post(new Op { Kind = KReplace, Path = path, Text = text ?? "", Enc = enc ?? Utf8, Bak = bak, OnFailed = onFailed });

    // Whole-file replace whose payload is serialized lazily on the writer thread (skipped if superseded in queue).
    public long Replace(string path, Func<string> textFn, Encoding enc = null, string bak = null, Action<string> onFailed = null)
        => Post(new Op { Kind = KReplace, Path = path, Text = "", TextFn = textFn ?? (() => ""), Enc = enc ?? Utf8, Bak = bak, OnFailed = onFailed });

    // Whole-file replace whose text write puts straight into path.tmp on the writer thread, returning the number of
    // characters. An IO error runs it again from the start; it is not run when the item is superseded in the queue. done:
    // called once, on the writing thread, after the last use of what write reads (written, failed for good or superseded).
    public long Replace(string path, Func<TextWriter, long> write, Encoding enc = null, string bak = null, Action<string> onFailed = null, Action done = null)
        => Post(new Op { Kind = KReplace, Path = path, Text = "", Write = write, Enc = enc ?? Utf8, Bak = bak, OnFailed = onFailed, Done = done });

    private long Post(Op op)
    {
        long tLock0 = Stopwatch.GetTimestamp(), tLock1;   // waitdiag: the time to enter the lock (OnPostLock, rec.post)
        if (Sync)
        {
            lock (_io)
            {
                tLock1 = Stopwatch.GetTimestamp();
                lock (_gate) { op.Seq = ++_posted; _lastSeqOf[op.Path] = op.Seq; }
                Do(op);
                Release(op);
                lock (_gate) { _done = op.Seq; Monitor.PulseAll(_gate); }
            }
            PostLocked(tLock0, tLock1);
            return op.Seq;
        }
        bool degraded;
        lock (_gate)
        {
            tLock1 = Stopwatch.GetTimestamp();
            op.Seq = ++_posted;
            _lastSeqOf[op.Path] = op.Seq;
            if (op.RotateTo != null) _lastSeqOf[op.RotateTo] = op.Seq;
            if (op.Kind == KReplace)
            {
                // overtaken while both wait — only when the older one is after the last report's barrier (review 3)
                if (_latestReplace.TryGetValue(op.Path, out var old) && old.Seq > _barrier) { old.Skip = true; old.TextFn = null; old.Write = null; old.OnFailed = null; }
                _latestReplace[op.Path] = op;
            }
            else _latestReplace.Remove(op.Path);   // an append between two replaces of one file: neither is skipped
            _q.Enqueue(op);
            if (_q.Count > _wQueueMax) _wQueueMax = _q.Count;
            if (_q.Count > BacklogWarn)
            {
                long now = Stopwatch.GetTimestamp();
                if (Secs(now - _lastBacklogNote) >= BacklogEverySecs) { _lastBacklogNote = now; NoteLocked($"RECWRITE: queue backed up: {_q.Count} waiting (done #{_done} of #{_posted})", null); }
            }
            degraded = _degraded;
            if (!degraded) StartLocked();
            Monitor.PulseAll(_gate);
        }
        PostLocked(tLock0, tLock1);
        if (degraded) DrainInline();
        return op.Seq;
    }

    private void PostLocked(long t0, long t1)
    {
        var cb = OnPostLock;
        if (cb != null) try { cb((t1 - t0) * 1000.0 / Stopwatch.Frequency); } catch { }
    }

    private void StartLocked()
    {
        if (_thread != null || _degraded) return;
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "AIRecordWriter" };
        _thread.Start();
    }

    // ------------------------------------------------------------------ the writer thread

    private void Run()
    {
        Op cur = null;
        try
        {
            while (true)
            {
                bool skip;
                lock (_gate)
                {
                    while (_q.Count == 0)
                    {
                        if (_stop) return;
                        Monitor.Wait(_gate);
                    }
                    cur = _q.Dequeue();
                    if (cur.Kind == KReplace && _latestReplace.TryGetValue(cur.Path, out var l) && ReferenceEquals(l, cur)) _latestReplace.Remove(cur.Path);
                    skip = cur.Skip;
                }
                OnDequeue?.Invoke();
                Finish(cur, skip);
                cur = null;
            }
        }
        catch (Exception e)
        {
            // review 4: outside an item's own guard. The item it held is still written (Do never throws), in its place.
            bool say;
            lock (_gate) { say = !_deathSaid; _deathSaid = true; }
            if (say) Note($"RECWRITE: the writer thread stopped ({e.GetType().Name}: {e.Message}); started again (said once)", null);
            if (cur != null) { bool skip; lock (_gate) skip = cur.Skip; try { Finish(cur, skip); } catch { Release(cur); lock (_gate) { _done = Math.Max(_done, cur.Seq); Monitor.PulseAll(_gate); } } }
        }
        finally
        {
            bool sayDegraded = false;
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                {
                    _thread = null;
                    if (!_stop)
                    {
                        // died (a normal end has _stop): again, or the posting thread from now on
                        if (_restarts < MaxRestarts) { _restarts++; if (_q.Count > 0) StartLocked(); }
                        else if (!_degraded) { _degraded = true; sayDegraded = true; }
                    }
                }
                Monitor.PulseAll(_gate);
            }
            if (sayDegraded) Note($"RECWRITE: the writer thread stopped {MaxRestarts + 1} times; the record files are written on the posting thread from now on (said once)", null);
            if (sayDegraded) DrainInline();
        }
    }

    private void Finish(Op op, bool skip)
    {
        if (skip) { lock (_gate) { Skipped++; _wSkipped++; } }
        else Do(op);
        Release(op);
        lock (_gate) { _done = Math.Max(_done, op.Seq); Monitor.PulseAll(_gate); }
    }

    // The item is not read any more: its owner is told, once.
    private static void Release(Op op)
    {
        var done = op.Done;
        op.Done = null; op.Write = null;
        if (done != null) try { done(); } catch { }
    }

    // degraded: the queue is written on this thread, in order
    private void DrainInline()
    {
        lock (_io)
            while (true)
            {
                Op op; bool skip;
                lock (_gate)
                {
                    if (_q.Count == 0) return;
                    op = _q.Dequeue();
                    if (op.Kind == KReplace && _latestReplace.TryGetValue(op.Path, out var l) && ReferenceEquals(l, op)) _latestReplace.Remove(op.Path);
                    skip = op.Skip;
                }
                Finish(op, skip);
            }
    }

    private static double Secs(long ticks) => ticks / (double)Stopwatch.Frequency;

    // An IO error (a sharing violation, access denied for a moment) is tried again after each of RetryDelaysMs; other
    // errors (a missing file, a bad path) are not. Returns the last error, null when it went.
    private Exception Retry(Action a, bool retry = true)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return null; }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && !(e is FileNotFoundException) && !(e is DirectoryNotFoundException))
            {
                if (!retry || RetryDelaysMs == null || i >= RetryDelaysMs.Length) return e;
                lock (_gate) { Retries++; _wRetries++; }
                Thread.Sleep(Math.Max(0, RetryDelaysMs[i]));
            }
            catch (Exception e) { return e; }
        }
    }

    // tmp -> path. File.Replace keeps the original until the new file is in; a runtime without it (NotSupportedException):
    // original -> .old, tmp -> original, .old back when that fails; .old becomes the .bak (or goes).
    private void Swap(Op op, string tmp)
    {
        BeforeSwap?.Invoke(tmp);
        if (!File.Exists(op.Path)) { File.Move(tmp, op.Path); return; }
        // always with a backup name: Win32 ReplaceFile without one can leave the original under no name or a temporary one
        // when it fails half way (ERROR_UNABLE_TO_MOVE_REPLACEMENT / _2); with one, the original is there and is put back
        string backup = op.Bak ?? op.Path + ".old";
        try
        {
            if (NoReplaceForTests) throw new PlatformNotSupportedException("test: no File.Replace");
            File.Replace(tmp, op.Path, backup, true);
            if (op.Bak == null) { try { File.Delete(backup); } catch { } }
            return;
        }
        catch (IOException) { PutBack(op.Path, backup, op.Bak == null); throw; }
        catch (UnauthorizedAccessException) { PutBack(op.Path, backup, op.Bak == null); throw; }
        catch (NotSupportedException e)
        {
            string old = op.Path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(op.Path, old);
            try { File.Move(tmp, op.Path); }
            catch
            {
                try { if (!File.Exists(op.Path)) File.Move(old, op.Path); } catch { }
                throw;
            }
            try
            {
                if (op.Bak != null) { if (File.Exists(op.Bak)) File.Delete(op.Bak); File.Move(old, op.Bak); }
                else File.Delete(old);
            }
            catch { }
            bool say;
            lock (_gate) { Fallbacks++; say = !_fallbackSaid; _fallbackSaid = true; }
            if (say) Note($"RECWRITE: no File.Replace on this runtime ({e.GetType().Name}) for {Short(op.Path)}; the original is moved aside and back instead (said once)", null);
        }
    }

    // A failed File.Replace left the original only under the backup name: it goes back to its own name (moved when the
    // backup is ours, copied when it is the kept .bak). Said in the notes.
    private void PutBack(string path, string backup, bool ours)
    {
        try
        {
            if (File.Exists(path) || !File.Exists(backup)) return;
            if (ours) File.Move(backup, path); else File.Copy(backup, path, false);
            Note($"RECWRITE: File.Replace failed half way for {Short(path)}; the original was put back from {Path.GetFileName(backup)}", null);
        }
        catch (Exception e) { Note($"RECWRITE: File.Replace failed half way for {Short(path)} and putting the original back failed too ({e.GetType().Name}: {e.Message}); it is in {Path.GetFileName(backup)}", null); }
    }

    // One item; never throws. True when it was written.
    private bool Do(Op op)
    {
        long t0 = Stopwatch.GetTimestamp(), t1 = 0;
        Exception err = null;
        string rotated = null, rotateErr = null;
        bool state = false, goals = false, retry = true, serialized = true;
        string text = op.Text ?? "";
        long chars = 0;   // the length of the text written (WindowLine's KB)
        try
        {
            if (op.TextFn != null)
            {
                serialized = false;
                var fn = op.TextFn;
                op.TextFn = null;
                text = fn() ?? "";
                serialized = true;
            }
            chars = text.Length;
            string name = Path.GetFileName(op.Path) ?? "";
            state = string.Equals(name, "exp_state.json", StringComparison.OrdinalIgnoreCase);
            goals = string.Equals(name, "goals.jsonl", StringComparison.OrdinalIgnoreCase);
            BeforeWrite?.Invoke(op.Path, text);
            lock (_gate) { if (_breaker.TryGetValue(op.Path, out var b) && b.until > Stopwatch.GetTimestamp()) { retry = false; BreakerSkips++; } }
            if (op.Kind == KAppend)
            {
                // the append alone is retried (a retry of append + rotation would write the line twice)
                err = Retry(() => WithDir(op.Path, () => File.AppendAllText(op.Path, text, op.Enc)), retry);
                if (err == null && op.RotateBytes > 0 && op.RotateTo != null)
                {
                    var fi = new FileInfo(op.Path);
                    if (fi.Exists && fi.Length > op.RotateBytes)
                    {
                        var re = Retry(() => File.Move(op.Path, op.RotateTo));
                        if (re == null) rotated = $"EXP: events.jsonl of {Member(op.Path)} rotated to {Path.GetFileName(op.RotateTo)} ({fi.Length / 1024} KB)";
                        else rotateErr = $"RECWRITE: rotating {Short(op.Path)} failed ({re.GetType().Name}: {re.Message}); the next check tries again";
                    }
                }
            }
            else
            {
                string tmp = op.Path + ".tmp";
                Action write = () => File.WriteAllText(tmp, text, op.Enc);
                if (op.Write != null)
                    write = () =>
                    {
                        using (var w = new StreamWriter(tmp, false, op.Enc, 4096))
                            try { chars = op.Write(w); }
                            catch (Exception e) when (!(e is IOException || e is UnauthorizedAccessException)) { serialized = false; throw; }
                    };
                err = Retry(() => WithDir(tmp, write), retry);
                t1 = Stopwatch.GetTimestamp();
                if (err == null) err = Retry(() => Swap(op, tmp), retry);
            }
        }
        catch (Exception e) { err = e; }
        long tEnd = Stopwatch.GetTimestamp();
        double ms = Secs(tEnd - t0) * 1000.0;
        lock (_gate)
        {
            if (op.Kind == KAppend) Kind(goals ? 1 : 0, ms);
            else if (goals) Kind(1, ms);
            else
            {
                double wMs = t1 != 0 ? Secs(t1 - t0) * 1000.0 : ms;
                Kind(state ? 2 : 4, wMs);
                if (t1 != 0) Kind(state ? 3 : 5, Secs(tEnd - t1) * 1000.0);
            }
            // the breaker: a success closes it; BreakAfter failures in a row open it for BreakSecs
            if (err == null) _breaker.Remove(op.Path);
            else
            {
                _breaker.TryGetValue(op.Path, out var b);
                int fails = b.fails + 1; long until = b.until;
                if (fails >= BreakAfter && until <= tEnd)
                {
                    until = tEnd + (long)(BreakSecs * Stopwatch.Frequency);
                    if (_breakSaid.Add(op.Path)) NoteLocked($"RECWRITE: {Short(op.Path)} failed {fails} times in a row; written without retries for {BreakSecs:F0} s at a time from now on (said once)", null);
                }
                _breaker[op.Path] = (fails, until);
            }
            if (err == null) { Writes++; _wWrites++; _wBytes += chars; }
            else
            {
                Failures++; _wFailed++;
                _failed.Add((op.Seq, Short(op.Path))); if (_failed.Count > 64) _failed.RemoveAt(0);
            }
            _wMs += ms; if (ms > _wMaxMs) { _wMaxMs = ms; _wMaxFile = Path.GetFileName(op.Path); }
            if (err != null && _failNotes < MaxFailureNotes)
            {
                _failNotes++;
                string what = serialized
                    ? $"writing {Short(op.Path)} failed after {(retry ? RetryDelaysMs?.Length ?? 0 : 0)} retries"
                    : $"serializing {Short(op.Path)} failed";
                NoteLocked($"RECWRITE: {what} ({err.GetType().Name}: {err.Message}){(op.Kind == KReplace ? "; the file on disk is as it was" : "")}{(_failNotes == MaxFailureNotes ? "; later failures are only counted" : "")}", null);
            }
            if (rotateErr != null) NoteLocked(rotateErr, null);
            if (ms > SlowMs)
            {
                long now = Stopwatch.GetTimestamp();
                if (Secs(now - _lastSlowNote) >= SlowEverySecs)
                {
                    _lastSlowNote = now;
                    NoteLocked($"RECWRITE: slow write {Short(op.Path)} {ms:F0} ms on the writer thread (queue {_q.Count}){(_slowUnsaid > 0 ? $"; {_slowUnsaid} more slow write(s) since the last line" : "")}", null);
                    _slowUnsaid = 0;
                }
                else _slowUnsaid++;
            }
            // the owner marks its data dirty again (always handed over, not limited like the lines)
            if (err != null && op.OnFailed != null) NoteLocked(op.Path, op.OnFailed);
        }
        if (rotated != null) Note(rotated, op.OnRotated);
        return err == null;
    }

    private void Kind(int k, double ms) { _kN[k]++; _kSum[k] += ms; if (ms > _kMax[k]) _kMax[k] = ms; }

    private static void WithDir(string path, Action write)
    {
        try { write(); }
        catch (DirectoryNotFoundException)
        {
            string dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) throw;
            Directory.CreateDirectory(dir);
            write();
        }
    }

    // the member folder's name (the log line of a rotation is written outside a character's scope)
    private static string Member(string path)
    {
        try { return Path.GetFileName(Path.GetDirectoryName(path)) ?? ""; } catch { return ""; }
    }

    // "<member>/<file>" (the folders above say nothing in a log line)
    private static string Short(string path)
    {
        try { return Path.Combine(Member(path), Path.GetFileName(path)); } catch { return path; }
    }

    private void Note(string msg, Action<string> cb) { lock (_gate) NoteLocked(msg, cb); }
    private void NoteLocked(string msg, Action<string> cb)
    {
        if (Sync)
        {
            // at once, on the calling thread
            try { if (cb != null) cb(msg); else OnNote?.Invoke(msg); } catch { }
            return;
        }
        if (_notes.Count < 64 || cb != null) _notes.Enqueue((msg, cb));
    }

    // Main thread, once a frame: the notes and callbacks of the writer (a rotation's count and line, a failed file handed
    // back, a slow write, a failure). log gets the lines without a callback of their own.
    public void Pump(Action<string> log)
    {
        while (true)
        {
            (string msg, Action<string> cb) n;
            lock (_gate) { if (_notes.Count == 0) return; n = _notes.Dequeue(); }
            try { if (n.cb != null) n.cb(n.msg); else log?.Invoke(n.msg); }
            catch (Exception e) { try { log?.Invoke($"RECWRITE: a writer callback failed ({e.GetType().Name}: {e.Message})"); } catch { } }
        }
    }

    // ------------------------------------------------------------------ waiting (blocks the caller)

    // Until everything posted up to seq is on disk (written, failed after its retries, or overtaken); false when the time
    // ran out first (-1: no limit). After a wait ran out, the waits of the next ShortWaitWindowSecs are at most
    // ShortWaitMs (a stuck disk does not stall every leaving / load in a row for seconds, review 4).
    // full (charsave 구현 2, review F3): this wait keeps its own time limit even then — the character file's join wait and the
    // leave / quit / shutdown flushes (AIRecords.Flush), once each and a moment the player waits for; the other waits are unchanged.
    public bool Wait(long seq, int timeoutMs = -1, bool full = false) => WaitImpl(seq, timeoutMs, full, false);

    // travelload (2026-11-16, AIReadAhead): a wait on a thread that is not the main one. Always its own time limit (no short
    // wait), and neither counted with the main thread's waits of the window nor starting a short-wait window: a read ahead
    // that waits must not show as the main thread's wait or shorten the main thread's next waits.
    public bool WaitOffMain(long seq, int timeoutMs) => WaitImpl(seq, timeoutMs, true, true);

    private bool WaitImpl(long seq, int timeoutMs, bool full, bool offMain)
    {
        bool degraded;
        lock (_gate) { if (_done >= seq) return true; degraded = _degraded; }
        if (degraded) { DrainInline(); lock (_gate) return _done >= seq; }
        long t0 = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (!full && Secs(t0 - _lastTimeout) < ShortWaitWindowSecs && (timeoutMs < 0 || timeoutMs > ShortWaitMs)) timeoutMs = ShortWaitMs;
            long end = timeoutMs < 0 ? long.MaxValue : t0 + (long)(timeoutMs / 1000.0 * Stopwatch.Frequency);
            try
            {
                while (_done < seq)
                {
                    if (_thread == null && _q.Count > 0 && !_degraded) StartLocked();
                    if (_degraded) break;
                    long left = end == long.MaxValue ? -1 : end - Stopwatch.GetTimestamp();
                    if (end != long.MaxValue && left <= 0) { if (!offMain) _lastTimeout = Stopwatch.GetTimestamp(); return false; }
                    Monitor.Wait(_gate, left < 0 ? 1000 : (int)Math.Max(1, Math.Min(1000, Secs(left) * 1000.0)));
                }
                if (!_degraded) return true;
            }
            finally
            {
                double ms = Secs(Stopwatch.GetTimestamp() - t0) * 1000.0;
                if (!offMain) { _wWaits++; _wWaitMs += ms; if (ms > _wWaitMax) _wWaitMax = ms; }
            }
        }
        // the thread died for good while this waited: the rest on this thread
        DrainInline();
        lock (_gate) return _done >= seq;
    }

    // AIPlanner: a report was held this long for the writer (counted in the window)
    public void CountHold(double ms) { lock (_gate) { _wHolds++; _wHoldMs += ms; if (ms > _wHoldMax) _wHoldMax = ms; } }

    public bool Flush(int timeoutMs = -1, bool full = false) { long seq; lock (_gate) seq = _posted; return Wait(seq, timeoutMs, full); }

    // travelload (2026-11-16, AIReadAhead): the sequence number of the last item posted for this file, 0 when none was. A
    // read made after Done reached it holds the file's content until a later post for the file (the number changes then).
    public long LastSeq(string path) { lock (_gate) return path != null && _lastSeqOf.TryGetValue(path, out long seq) ? seq : 0; }

    // the last item posted for this file (before a read of it)
    public bool WaitPath(string path, int timeoutMs = -1, bool full = false)
    {
        long seq; lock (_gate) { if (path == null || !_lastSeqOf.TryGetValue(path, out seq)) return true; }
        return Wait(seq, timeoutMs, full);
    }

    // the last item posted for any file under this folder (before a load of the folder's files)
    public bool WaitUnder(string dir, int timeoutMs = -1)
    {
        if (string.IsNullOrEmpty(dir)) return true;
        string pre = dir.TrimEnd('/', '\\');
        long seq = 0;
        lock (_gate)
            foreach (var kv in _lastSeqOf)
                if (kv.Value > seq && kv.Key.Length > pre.Length && kv.Key.StartsWith(pre, StringComparison.OrdinalIgnoreCase) && (kv.Key[pre.Length] == '/' || kv.Key[pre.Length] == '\\'))
                    seq = kv.Value;
        return seq == 0 || Wait(seq, timeoutMs);
    }

    // Writes what is queued (at most timeoutMs), then lets the thread end (mod shutdown); a later post starts it again.
    // The join is at most a second: a thread stuck in a write is left (it is a background thread).
    public bool Stop(int timeoutMs = -1)
    {
        bool ok = Flush(timeoutMs);
        Thread t;
        lock (_gate) { _stop = true; t = _thread; Monitor.PulseAll(_gate); }
        if (t != null && ok) t.Join(timeoutMs < 0 ? 1000 : Math.Max(1, Math.Min(1000, timeoutMs)));
        return ok;
    }

    // tests: whether the thread is alive
    public bool Running { get { lock (_gate) return _thread != null; } }

    // The writer's 30 s window (the mod logs it as "EXPWRITER 30s: ..." after the PERF line), then a fresh window:
    // "ops 12 (34 KB, writer 8.1 ms, longest 3.2 ms exp_state.json; overtaken 1, failed 0, retried 0, queue max 3, now 0);
    //  exp.event 6/max 1.2/sum 3.0ms, ...; main-thread waits 0 (max 0.0 ms), reports held 1 (max 4.1 ms)"
    // A stall that moved off the main thread shows here as a long op (and a slow-write note), not in a HITCH line.
    public string WindowLine()
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.Append($"ops {_wWrites + _wFailed} ({_wBytes / 1024} KB, writer {_wMs:F1} ms, longest {_wMaxMs:F1} ms{(_wMaxFile != "" ? " " + _wMaxFile : "")}; overtaken {_wSkipped}, failed {_wFailed}, retried {_wRetries}, queue max {_wQueueMax}, now {_q.Count}{(_degraded ? ", ON THE POSTING THREAD" : "")})");
            for (int k = 0; k < Kinds.Length; k++)
                sb.Append(k == 0 ? "; " : ", ").Append(Kinds[k]).Append(' ').Append(_kN[k]).Append("/max ").Append(_kMax[k].ToString("F1")).Append("/sum ").Append(_kSum[k].ToString("F1")).Append("ms");
            sb.Append($"; main-thread waits {_wWaits} (max {_wWaitMax:F1} ms, sum {_wWaitMs:F1} ms), reports held {_wHolds} (max {_wHoldMax:F1} ms)");
            _wWrites = 0; _wSkipped = 0; _wFailed = 0; _wRetries = 0; _wQueueMax = _q.Count; _wBytes = 0; _wMs = 0; _wMaxMs = 0; _wMaxFile = "";
            Array.Clear(_kN, 0, _kN.Length); Array.Clear(_kSum, 0, _kSum.Length); Array.Clear(_kMax, 0, _kMax.Length);
            _wWaits = 0; _wWaitMs = 0; _wWaitMax = 0; _wHolds = 0; _wHoldMs = 0; _wHoldMax = 0;
            return sb.ToString();
        }
    }
}

// AIPlanner: a built report is sent once the writer has written everything posted before it was built (the goal end it
// speaks of is in events.jsonl when the bridge reads it). After capSecs it goes anyway (a stuck disk must not stop the
// upper model); the caller says so in the log.
public static class AIRecordGate
{
    public enum Go { Send, Hold, SendLate }
    public const float CapSecs = 5f;
    public static Go Report(long done, long need, float heldSecs, float capSecs = CapSecs)
        => done >= need ? Go.Send : heldSecs >= capSecs ? Go.SendLate : Go.Hold;
}
