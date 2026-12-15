// AILogQueue — the mod's Player.log lines handed to one background thread (2026-11-14 logbg; investigation
// work/2026-11/2026-11-13-준비계산-나누기/log-stall.md, report logbg-impl-1.md). On this PC every file operation on the C:
// volume stalls 30–100 ms (up to 250 ms) on a 0.68 / 1.36 s grid while the stall is on; Unity writes Player.log
// synchronously on the thread that calls Debug.Log, so a mod line written from the main thread at a grid moment froze
// the frame (6–23 % of the ≥50 ms stall time of the free-play runs, HITCH "log" sections of 30–250 ms).
//
// - The caller (main thread) makes the whole line (prefix, t=, @member: what Unity would have printed) and posts it here;
//   the post is a lock and an enqueue (microseconds). One writer thread hands the lines to the sink (the mod: Debug.Log /
//   Debug.LogError) in the order they were posted: the mod's lines keep their relative order. Lines the game itself
//   writes on the main thread meanwhile may land between them a little differently (by the queue's delay, normally well
//   under a millisecond; at most the length of a stall).
// - Pattern and fallbacks of the record writer (Core/AIRecordWriter.cs): a writer thread that dies is started again
//   (MaxRestarts), after that ("degraded") the lines are written on the posting thread — what is queued at once — (said
//   once); Flush / Stop wait with a time limit (world leave, Application.quitting, a mod reload / unload) and never
//   forever; a sink that throws is counted, never thrown back.
// - 구현 2 (review 2): a writer thread that hangs (the queue has lines and nothing was written for StallSecs) is given
//   up: the next post says so and writes the queue on the posting thread, so the mod's lines never vanish silently
//   behind a stuck thread. A line the hung thread still holds is written whenever its call returns (that one line lands
//   after the lines written meanwhile). 구현 3 (review B): that thread then takes the queue back (said; the first
//   MaxStallNotes stalls and recoveries are said, later ones counted), so one long stall does not leave the rest of the
//   session synchronous. A writer that died too often stays given up.
// - Backpressure: at most Capacity lines wait. A line posted to a full queue is dropped and counted (the game must not
//   wait for the disk); the next post that fits returns a notice line that says how many were dropped. A queue longer
//   than BacklogWarn returns a notice at most once per BacklogEverySecs. The caller logs a notice like any other line
//   (Post returns it; it is not posted by itself because only the caller can make the line's prefix with the game time).
// - Inline (구현 2, review 6; the mod's logsync.on): every post writes on the posting thread at once (the old
//   synchronous behaviour, for crash hunting). 구현 3 (review A): turning it on first lets the writer finish what is
//   queued, and the writer thread ends instead of taking lines posted after the switch. WriteDirect: one line on the calling thread now, past the queue (a flush
//   that did not finish says so even when the writer is stuck).
// - WindowLine: the 30 s line (the mod logs "LOGQ 30s: ..." after the EXPWRITER line): lines written, the writer's
//   longest single line (a C: stall shows here now instead of in a HITCH line), slow lines, the queue's longest,
//   dropped lines, the main thread's longest post.
// - Sync (tests): the sink runs on the calling thread at once.
// Unity-free (Tools/core-tests LogQueueTests).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

public sealed class AILogQueue
{
    public const int KLog = 0, KError = 1;

    private readonly Action<int, string> _sink;
    public readonly bool Sync;
    private readonly object _gate = new object();
    private readonly object _io = new object();   // degraded / inline mode: one posting thread writes at a time, in order
    private readonly Queue<(int kind, string line)> _q = new Queue<(int, string)>();
    private Thread _thread;
    private bool _stop, _degraded, _deathSaid, _degradedSaid;
    private int _restarts;
    private long _posted, _done;
    private long _lastProgress;   // when a line was last written, or the queue last stopped being empty

    // limits
    // 구현 2 (review 9): the mod's lines are 639 chars on average (Player-run1.log, longest 152,803): 10,000 lines are
    // ~13 MB of UTF-16 strings (more with long lines). At 15–30 lines a second that is 5–11 minutes of a writer that
    // writes nothing — and a stuck writer is given up after StallSecs anyway — so the cap is only a last bound.
    public int Capacity = 10000;
    public int BacklogWarn = 500;         // a queue longer than this gives a notice (at most one per BacklogEverySecs)
    public double BacklogEverySecs = 30;
    public double SlowMs = 30;            // a line the sink took this long for is counted as slow (the C: stall's size)
    public int MaxRestarts = 3;
    public double StallSecs = 5;          // lines waiting and none written this long: the writer is given up (구현 2)
    public int MaxStallNotes = 5;
    private bool _stallDegraded;   // degraded because the writer hung (not because it died): it may take the queue back
    private int _stalls, _recoveries; private long _stalledAt;
    public int Stalls { get { lock (_gate) return _stalls; } }
    public int Recoveries { get { lock (_gate) return _recoveries; } }
    // 구현 3 (review A): Inline on — what is queued is first written by the writer (bounded wait), then the flag is set;
    // the writer thread, which checks the flag under the lock before it takes a line, ends at its next wake. So no line
    // posted after the switch is taken by the writer, and the order holds across the switch.
    private volatile bool _inline;
    public bool Inline
    {
        get => _inline;
        set
        {
            if (value && !_inline) Flush(1000);
            lock (_gate) { _inline = value; Monitor.PulseAll(_gate); }
        }
    }
    // tests: runs on the writer before each line (a test holds the writer with it / kills the thread with it)
    public Action OnDequeue;

    // totals
    public long Written { get { lock (_gate) return _written; } }
    public long Dropped { get { lock (_gate) return _dropped; } }
    public int SinkFailures { get { lock (_gate) return _sinkFailures; } }
    public int Restarts { get { lock (_gate) return _restarts; } }
    public bool Degraded { get { lock (_gate) return _degraded; } }
    public bool Running { get { lock (_gate) return _thread != null; } }
    public int Queued { get { lock (_gate) return _q.Count; } }
    public long Posted { get { lock (_gate) return _posted; } }
    public long Done { get { lock (_gate) return _done; } }
    private long _written, _dropped, _droppedUnsaid;
    private int _sinkFailures;
    private long _lastBacklogNote = long.MinValue / 2;
    // the 30 s window
    private int _wLines, _wSlow, _wQueueMax; private long _wChars, _wDropped; private double _wMs, _wMaxMs, _wPostMaxMs;
    private string _deathNote, _degradedNote;

    public AILogQueue(Action<int, string> sink, bool sync = false) { _sink = sink ?? ((k, l) => { }); Sync = sync; }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // ------------------------------------------------------------------ posting (the main thread; any thread may post)

    // Queues one finished line (kind KLog / KError). Returns a notice to log as a further line (dropped lines, a long
    // queue, the writer thread restarted, hung or given up), or null — almost always null.
    public string Post(int kind, string line)
    {
        line = line ?? "";
        if (Sync) { lock (_io) { lock (_gate) _posted++; Write(kind, line); lock (_gate) { _done++; Monitor.PulseAll(_gate); } } return null; }
        long t0 = Stopwatch.GetTimestamp();
        string notice = null;
        bool inline;
        lock (_gate)
        {
            if (_q.Count >= Capacity && !_degraded && !_inline) { _dropped++; _droppedUnsaid++; _wDropped++; return null; }
            if (_q.Count == 0) _lastProgress = t0;   // a wait for the writer starts now
            _posted++;
            _q.Enqueue((kind, line));
            int n = _q.Count;
            if (n > _wQueueMax) _wQueueMax = n;
            // 구현 2: lines were waiting before this one and nothing was written for StallSecs: the writer is hung
            if (!_degraded && !_inline && n > 1 && Ms(t0 - _lastProgress) >= StallSecs * 1000.0)
            {
                // 구현 3 (review B): given up until it writes again — the thread that comes back from its long write takes
                // the queue back (Run), so one long stall does not make the rest of the session synchronous
                _degraded = true; _stallDegraded = true; _stalls++; _stalledAt = t0;
                if (_stalls <= MaxStallNotes)
                    _degradedNote = $"LOGQ: the log writer thread wrote nothing for {Ms(t0 - _lastProgress) / 1000.0:F1} s with {n - 1} line(s) waiting (stuck in a write?); the lines are written on the posting thread until it writes again (stall #{_stalls}{(_stalls == MaxStallNotes ? "; later ones are only counted" : "")})";
            }
            if (_droppedUnsaid > 0)
            {
                notice = $"LOGQ: {_droppedUnsaid} line(s) were dropped: the queue was full ({Capacity} lines waiting for the writer thread; {_dropped} dropped in all)";
                _droppedUnsaid = 0;
            }
            else if (_degradedNote != null) { notice = _degradedNote; _degradedNote = null; }
            else if (n > BacklogWarn && !_degraded && Ms(t0 - _lastBacklogNote) >= BacklogEverySecs * 1000.0)
            {
                _lastBacklogNote = t0;
                notice = $"LOGQ: queue backed up: {n} lines waiting for the writer thread (written {_written}; the writer's longest line in this window {_wMaxMs:F0} ms)";
            }
            else if (_deathNote != null) { notice = _deathNote; _deathNote = null; }
            inline = _degraded || _inline;
            if (!inline) StartLocked();
            Monitor.PulseAll(_gate);
        }
        if (inline) DrainInline();
        double ms = Ms(Stopwatch.GetTimestamp() - t0);
        lock (_gate) if (ms > _wPostMaxMs) _wPostMaxMs = ms;
        return notice;
    }

    // One line on the calling thread now, not through the queue (it lands before what still waits); counted as written.
    public void WriteDirect(int kind, string line) => Write(kind, line ?? "");

    private void StartLocked()
    {
        if (_thread != null || _degraded) return;
        _stop = false;
        try
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "AILogQueue" };
            _thread.Start();
        }
        catch (Exception e)
        {
            // no thread on this runtime: the posting thread writes from now on
            _thread = null; _degraded = true;
            if (!_degradedSaid) { _degradedSaid = true; _degradedNote = $"LOGQ: the log writer thread could not start ({e.GetType().Name}: {e.Message}); the lines are written on the posting thread (said once)"; }
        }
    }

    // ------------------------------------------------------------------ the writer thread

    private void Run()
    {
        (int kind, string line) cur = default; bool holding = false;
        try
        {
            while (true)
            {
                bool recover = false;
                lock (_gate)
                {
                    // 구현 3 (review B): back from a write that took longer than StallSecs — this thread is alive, so it
                    // takes the queue back (Recover) instead of leaving the session to the posting thread
                    while (_q.Count == 0 && !(_degraded && _stallDegraded))
                    {
                        // 구현 3 (review A): Inline (logsync.on) ends the thread too: no line posted after the switch is taken here
                        if (_stop || _degraded || _inline) return;
                        Monitor.Wait(_gate);
                    }
                    if (_degraded && _stallDegraded) recover = true;
                    else
                    {
                        if (_degraded || _inline) return;   // given up (died too often, or no thread) / inline: the posting thread writes the queue
                        cur = _q.Dequeue(); holding = true;
                    }
                }
                if (recover) { Recover(); continue; }
                OnDequeue?.Invoke();
                Finish(cur.kind, cur.line);
                holding = false;
            }
        }
        catch (Exception e)
        {
            // outside a line's own guard (the sink's errors are caught in Write): the line held is still written, in its place
            lock (_gate) { if (!_deathSaid) { _deathSaid = true; _deathNote = $"LOGQ: the log writer thread stopped ({e.GetType().Name}: {e.Message}); started again (said once)"; } }
            if (holding) { try { Finish(cur.kind, cur.line); } catch { lock (_gate) { _done++; Monitor.PulseAll(_gate); } } }
        }
        finally
        {
            bool demoted = false;
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                {
                    _thread = null;
                    if (!_stop && !_degraded && !_inline)   // an end for Inline is not a death (구현 3, review A)
                    {
                        if (_restarts < MaxRestarts) { _restarts++; if (_q.Count > 0) StartLocked(); }
                        else
                        {
                            _degraded = true; demoted = true;
                            if (!_degradedSaid) { _degradedSaid = true; _degradedNote = $"LOGQ: the log writer thread stopped {MaxRestarts + 1} times; the lines are written on the posting thread from now on (said once)"; }
                        }
                    }
                }
                Monitor.PulseAll(_gate);
            }
            // 구현 2 (review 4): what is queued is written now, not at the next post (there may be none: a quit)
            if (demoted) DrainInline();
        }
    }

    // The writer is back after a stall: under _io (no posting thread is writing in DrainInline meanwhile, and DrainInline
    // looks at the mode again before each line) the queue goes back to this thread.
    private void Recover()
    {
        lock (_io)
            lock (_gate)
            {
                if (!(_degraded && _stallDegraded)) return;
                long now = Stopwatch.GetTimestamp();
                _degraded = false; _stallDegraded = false; _recoveries++; _lastProgress = now;
                if (_recoveries <= MaxStallNotes)
                {
                    string n = $"LOGQ: the log writer thread writes again after {Ms(now - _stalledAt) / 1000.0:F1} s; the lines go to it again (recovery #{_recoveries})";
                    _degradedNote = _degradedNote == null ? n : _degradedNote + " / " + n;
                }
                Monitor.PulseAll(_gate);
            }
    }

    private void Finish(int kind, string line)
    {
        Write(kind, line);
        lock (_gate) { _done++; _lastProgress = Stopwatch.GetTimestamp(); Monitor.PulseAll(_gate); }
    }

    // one line to the sink; never throws
    private void Write(int kind, string line)
    {
        long t0 = Stopwatch.GetTimestamp();
        bool ok = true;
        try { _sink(kind, line); } catch { ok = false; }
        double ms = Ms(Stopwatch.GetTimestamp() - t0);
        lock (_gate)
        {
            if (ok) { _written++; _wLines++; _wChars += line.Length; } else _sinkFailures++;
            _wMs += ms; if (ms > _wMaxMs) _wMaxMs = ms; if (ms >= SlowMs) _wSlow++;
        }
    }

    // degraded / inline: what is queued is written on this thread, in order
    private void DrainInline()
    {
        lock (_io)
            while (true)
            {
                (int kind, string line) it;
                lock (_gate) { if (_q.Count == 0 || !(_degraded || _inline)) return; it = _q.Dequeue(); }   // the writer took the queue back: its lines
                Finish(it.kind, it.line);
            }
    }

    // ------------------------------------------------------------------ waiting (blocks the caller; rare)

    // Until every line posted before this call is written (true), or timeoutMs ran out first (false; -1: no limit).
    public bool Flush(int timeoutMs = -1)
    {
        long seq; bool inline;
        lock (_gate) { seq = _posted; if (_done >= seq) return true; inline = _degraded || _inline; }
        if (inline) { DrainInline(); lock (_gate) return _done >= seq; }
        long t0 = Stopwatch.GetTimestamp();
        bool degraded;
        lock (_gate)
        {
            while (_done < seq)
            {
                if (_thread == null && _q.Count > 0 && !_degraded) StartLocked();
                if (_degraded) break;
                int left = timeoutMs < 0 ? 1000 : timeoutMs - (int)Ms(Stopwatch.GetTimestamp() - t0);
                if (left <= 0) return false;
                Monitor.Wait(_gate, Math.Min(1000, left));
            }
            degraded = _degraded;
        }
        // 구현 2 (review 3): only a writer given up meanwhile leaves the rest to this thread; a normal end does not drain
        // (lines another thread posted since are the writer's, in their place)
        if (degraded) DrainInline();
        lock (_gate) return _done >= seq;
    }

    // Writes what is queued (at most timeoutMs), then lets the thread end (mod reload / unload); a later post starts it
    // again. The join is at most a second: a thread stuck in a write is left (it is a background thread).
    public bool Stop(int timeoutMs = -1)
    {
        bool ok = Flush(timeoutMs);
        Thread t;
        lock (_gate) { _stop = true; t = _thread; Monitor.PulseAll(_gate); }
        if (t != null && ok) t.Join(timeoutMs < 0 ? 1000 : Math.Max(1, Math.Min(1000, timeoutMs)));
        return ok;
    }

    // ------------------------------------------------------------------ the 30 s window

    // "lines 512 (61 KB), writer 40.2 ms, longest 63.0 ms, slow (>=30 ms) 1, queue max 4, now 0, dropped 0; main-thread
    //  post max 0.012 ms" — then a fresh window. With the C: stall on, "longest" and "slow" carry it (off the main thread).
    public string WindowLine()
    {
        lock (_gate)
        {
            string s = $"lines {_wLines} ({_wChars / 1024} KB), writer {_wMs:F1} ms, longest {_wMaxMs:F1} ms, slow (>={SlowMs:F0} ms) {_wSlow}, queue max {_wQueueMax}, now {_q.Count}, dropped {_wDropped}"
                + (_sinkFailures > 0 ? $", sink failures {_sinkFailures}" : "") + (_degraded ? ", ON THE POSTING THREAD" : "") + (_inline ? ", INLINE (logsync.on)" : "") + (Sync ? ", sync" : "")
                + $"; main-thread post max {_wPostMaxMs:F3} ms";
            _wLines = 0; _wSlow = 0; _wQueueMax = _q.Count; _wChars = 0; _wDropped = 0; _wMs = 0; _wMaxMs = 0; _wPostMaxMs = 0;
            return s;
        }
    }
}
