// AIFileWatch — the switch files and the few files the mod polls (exists / length / last write time), looked at by one
// background thread; the main thread reads a snapshot (2026-11-14 logbg, log-stall.md 6절 1c, report logbg-impl-1.md).
// On this PC even a path-only look (File.Exists, FileInfo.Refresh) on the C: volume stalls 30–100 ms on the 0.68 / 1.36 s
// grid while the stall is on; AITestSwitches.Refresh alone made ~18 File.Exists calls a second on the main thread.
//
// - Get(path) / Exists(path): the snapshot. The first time a path is asked for it is looked at once on the calling thread
//   (the answer is then exactly what File.Exists said) and from then on by the poll thread every PollMs. A file that
//   appears or goes is seen by the main thread at most one poll round later (PollMs + the round's own time; a round that
//   meets a stall takes that much longer, the main thread does not wait for it).
// - Set(path, exists): the mod created or deleted the file itself: the snapshot says so at once (no file access), and a
//   poll round that looked at the path before is not published over it.
// - The answer is that of File.Exists (a file, not a folder; any error = not there) plus the length and the last write time
//   (FileInfo) for the callers that reload a file when it changed.
// - 구현 2 (review 5): a poll thread that dies is started again at the next Get (MaxRestarts times); after that, or when
//   no thread can start, every Get looks at the file itself (the old behaviour). Said once each (TakeNotice).
// - Sync (tests): every Get looks at the file at once (the old behaviour).
// Unity-free (Tools/core-tests LogQueueTests, FW group).
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

public sealed class AIFileWatch
{
    public struct Stat
    {
        public bool Exists; public long Length; public DateTime WriteUtc;
        public override string ToString() => Exists ? $"exists {Length} B {WriteUtc:O}" : "absent";
    }

    private sealed class Entry { public Stat S; public int Ver; }

    public readonly bool Sync;
    public int PollMs = 500;
    public int MaxPaths = 256;            // more distinct paths are looked at on the calling thread each time (never expected)
    // how a path is looked at (tests: a slow disk)
    public Func<string, Stat> Probe = Look;

    private readonly object _gate = new object();
    private readonly Dictionary<string, Entry> _snap = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _paths = new List<string>();
    private Thread _thread;
    private bool _stop;
    private long _rounds;
    private double _maxRoundMs;
    // 구현 2 (review 5): a poll thread that dies is started again at the next Get (MaxRestarts); after that, or when no
    // thread can be started, every Get looks at the file itself again (the old behaviour: correct, on the caller's thread).
    // Each is said once through TakeNotice (the mod logs it).
    public int MaxRestarts = 3;
    private int _restarts;
    private bool _direct;
    private string _notice;
    public long Rounds { get { lock (_gate) return _rounds; } }
    public int Count { get { lock (_gate) return _paths.Count; } }
    public bool Running { get { lock (_gate) return _thread != null; } }
    public bool Direct { get { lock (_gate) return _direct; } }
    public int Restarts { get { lock (_gate) return _restarts; } }
    // tests: runs on the poll thread at each round (a test kills the thread with it); no thread can be started
    public Action OnRound;
    public bool NoThreadForTests;
    // the line to log once (a dead poll thread started again, or the fall-back to direct looks); null: nothing new
    public string TakeNotice() { lock (_gate) { string n = _notice; _notice = null; return n; } }
    // the poll thread's longest round since the last read (a stall shows here, off the main thread)
    public double TakeMaxRoundMs() { lock (_gate) { double m = _maxRoundMs; _maxRoundMs = 0; return m; } }

    public AIFileWatch(bool sync = false) { Sync = sync; }

    // File.Exists + FileInfo; never throws
    public static Stat Look(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return default;
            var fi = new FileInfo(path);
            if (!fi.Exists) return default;
            return new Stat { Exists = true, Length = fi.Length, WriteUtc = fi.LastWriteTimeUtc };
        }
        catch { return default; }
    }

    private Stat SafeProbe(string path) { try { return Probe(path); } catch { return default; } }

    public bool Exists(string path) => Get(path).Exists;

    public Stat Get(string path)
    {
        if (string.IsNullOrEmpty(path)) return default;
        if (Sync) return SafeProbe(path);
        bool direct;
        lock (_gate)
        {
            direct = _direct;
            if (!direct && _snap.TryGetValue(path, out var e))
            {
                if (_thread == null && !_stop) StartLocked();   // died: started again (said once)
                if (!_direct) return e.S;
                direct = true;
            }
        }
        if (direct) return SafeProbe(path);   // no poll thread any more: the file itself, as before
        // first time: once here, exactly as File.Exists would have answered
        Stat s = SafeProbe(path);
        lock (_gate)
        {
            if (_snap.TryGetValue(path, out var e)) return e.S;   // another thread added it meanwhile
            if (_paths.Count >= MaxPaths) return s;
            _snap[path] = new Entry { S = s };
            _paths.Add(path);
            StartLocked();
        }
        return s;
    }

    // the mod created / deleted the file itself
    public void Set(string path, bool exists)
    {
        if (string.IsNullOrEmpty(path) || Sync) return;
        lock (_gate)
        {
            if (!_snap.TryGetValue(path, out var e)) return;   // not watched: the next Get looks at it
            e.Ver++;
            e.S = exists ? new Stat { Exists = true, Length = e.S.Exists ? e.S.Length : 0, WriteUtc = DateTime.UtcNow } : default;
        }
    }

    private bool _died;
    private void StartLocked()
    {
        if (_thread != null || _direct) return;
        if (_died)
        {
            if (_restarts >= MaxRestarts) { GoDirectLocked($"stopped {MaxRestarts + 1} times"); return; }
            _restarts++; _died = false;
        }
        _stop = false;
        try
        {
            if (NoThreadForTests) throw new NotSupportedException("test: no thread");
            _thread = new Thread(Run) { IsBackground = true, Name = "AIFileWatch" }; _thread.Start();
        }
        catch (Exception e) { _thread = null; GoDirectLocked($"could not start ({e.GetType().Name}: {e.Message})"); }
    }

    private void GoDirectLocked(string why)
    {
        _direct = true;
        _notice = $"SWITCH-POLL: the switch poll thread {why}; the switch files are looked at on the main thread again, as before logbg (said once)";
    }

    private void Run()
    {
        var batch = new List<(string path, int ver)>();
        try
        {
            while (true)
            {
                OnRound?.Invoke();
                lock (_gate)
                {
                    if (_stop) return;
                    batch.Clear();
                    foreach (var p in _paths) batch.Add((p, _snap[p].Ver));
                }
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var looked = new Stat[batch.Count];
                for (int i = 0; i < batch.Count; i++) looked[i] = SafeProbe(batch[i].path);
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                lock (_gate)
                {
                    for (int i = 0; i < batch.Count; i++)
                        if (_snap.TryGetValue(batch[i].path, out var e) && e.Ver == batch[i].ver) e.S = looked[i];   // not over a Set made meanwhile
                    _rounds++; if (ms > _maxRoundMs) _maxRoundMs = ms;
                    Monitor.PulseAll(_gate);
                    if (_stop) return;
                    Monitor.Wait(_gate, Math.Max(1, PollMs));
                }
            }
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                _died = true;
                if (_restarts == 0 && _notice == null) _notice = $"SWITCH-POLL: the switch poll thread stopped ({e.GetType().Name}: {e.Message}); started again at the next look (said once)";
            }
        }
        finally { lock (_gate) { if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null; Monitor.PulseAll(_gate); } }
    }

    // tests / callers that must see the disk now: until a full round that started after this call is published
    public bool WaitRound(int timeoutMs = 5000)
    {
        if (Sync) return true;
        long until = Environment.TickCount + timeoutMs;
        lock (_gate)
        {
            long want = _rounds + 2;   // the round running now may have read before the call
            Monitor.PulseAll(_gate);   // wakes a poll thread that sleeps
            while (_rounds < want)
            {
                if (_thread == null) return false;
                int left = (int)(until - Environment.TickCount);
                if (left <= 0) return false;
                Monitor.Wait(_gate, Math.Min(left, 100));
                Monitor.PulseAll(_gate);
            }
            return true;
        }
    }

    public void Stop(int timeoutMs = 1000)
    {
        Thread t;
        lock (_gate) { _stop = true; t = _thread; Monitor.PulseAll(_gate); }
        if (t != null) t.Join(Math.Max(1, timeoutMs));
    }
}

// The mod's one watch (AITestSwitches, AITestControl, AIMoveTrace, AISceneLog, AIChatWindow, AIYesNo, AIVitals,
// AICharacterStore): Exists / Get read the snapshot; Gone / Made after the mod deleted / created a watched file itself.
public static class AIFileFlags
{
    public static readonly AIFileWatch Watch = new AIFileWatch();
    public static bool Exists(string path) => Watch.Exists(path);
    public static AIFileWatch.Stat Get(string path) => Watch.Get(path);
    public static void Gone(string path) => Watch.Set(path, false);
    public static void Made(string path) => Watch.Set(path, true);
    public static void Stop() => Watch.Stop(1000);
}
