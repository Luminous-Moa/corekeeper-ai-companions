// AIReadAhead — one record file read and parsed off the main thread before its first use (travelload 2026-11-16,
// work/2026-11/2026-11-15-플레이끊김/prep368.md A1, travelload-impl.md). The base14g frame 23:04:47.616 (380.3 ms, CPU
// 19.5 ms) was AITravel.Ensure's first read of Claude's travel-memory.json (285 KB) inside a decision preparation step:
// File.ReadAllText waited on the file open / read. Now the join starts the read here (AITravel.ReadAhead) and the first
// Ensure takes what it read; the main thread touches no file then.
// - Start (main thread): notes the record writer's last post for the file (AIRecordWriter.LastSeq) and queues the work on
//   a pool thread: wait for the writer up to that post (AIRecordWriter.WaitOffMain: not one of the main thread's waits), the
//   file's presence, its text (Read: the text File.ReadAllText(path, UTF-8) gives, and the file's length), then Parse (the
//   mod's JsonUtility.FromJson: [ThreadSafe] in the game's UnityEngine.JSONSerializeModule, checked 2026-11-16).
// - Settle (main thread, each frame of a join until true): a read that cannot be taken is read again on the pool, never on the main
//   thread — one the writer posted to since or was still busy with, again; one that failed, once more (GaveUp when that fails too: the
//   owner then does what it does for a file that cannot be read). A member acts only when all it reads at its join is settled
//   (AIPlayerSpikeMod.JoinReadsReady).
// - TryTake (main thread): true = what the old read would read now (no post for the file since Start: the same last post,
//   and the writer had done it before the read). Waits for the work while it runs (the old read waited as long). False
//   (with the reason) = read the file the old way: a post for the file since Start, the writer's wait ran out, the read failed (an IO error at the join tells nothing of
//   the later read), or the work did not end within the given time. A file there only as a whole <file>.tmp or as <file>.old is read
//   from that (Source); the next save writes it under its own name. A parse error is the content's: kept (Error).
// - Nothing here logs or touches Unity: the caller says what happened from the fields (times, bytes, the reason).
// Unity-free (Tools/core-tests ReadAheadTests).
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

public static class AIReadAheadFiles
{
    public delegate string ReadText(string path, out long bytes);
    // the text File.ReadAllText(path, Encoding.UTF8) gives (its reader: UTF-8, a byte order mark read and dropped) and the
    // length of the file it was read from
    public static string Disk(string path, out long bytes)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
        using (var r = new StreamReader(fs, Encoding.UTF8, true))
        {
            string text = r.ReadToEnd();
            bytes = fs.Length;
            return text;
        }
    }

    // The file's text; a save cut by a crash left it as a whole .tmp or as .old: that one, in the order WaitPath puts them back.
    public static string ReadPrimaryOrTmp(string path, Func<string, bool> looksWhole, string missingValue = null)
        => ReadWhole(path, File.Exists, p => File.ReadAllText(p, Encoding.UTF8), looksWhole, out _) ?? missingValue;

    public static string ReadWhole(string path, Func<string, bool> exists, Func<string, string> read, Func<string, bool> looksWhole, out string source)
    {
        source = path;
        if (exists(path)) return read(path);
        if (exists(path + ".tmp"))
        {
            string text = read(path + ".tmp");
            if (looksWhole(text)) { source = path + ".tmp"; return text; }
        }
        if (exists(path + ".old")) { source = path + ".old"; return read(source); }
        return null;
    }

    public enum Next { Wait, Again, Retry, Ready }
    // What a join does with a read: a read that does not hold the file's content now is read again, one that failed only once more.
    public static Next After(bool done, bool postedSince, bool writerBusy, bool readFailed, bool retried)
        => !done ? Next.Wait : postedSince || writerBusy ? Next.Again : readFailed && !retried ? Next.Retry : Next.Ready;

    // The read of this world and path, once: false while there is none or it is not settled yet (it stays); true: its value, or what stopped it
    // (failed: read twice in the background, never on the main thread).
    public static bool TryTakeFor<T>(ref AIReadAhead<T> slot, AIRecordWriter writer, string world, string path, out T value, out Exception failed) where T : class
    {
        value = null; failed = null;
        if (slot == null || slot.Key != world || !string.Equals(slot.Path, path, StringComparison.Ordinal) || !AIReadAhead<T>.Settle(ref slot, writer, out _)) return false;
        var ahead = slot; slot = null;
        if (ahead.GaveUp) failed = ahead.Error; else value = ahead.Value;
        return true;
    }
}

public sealed class AIReadAhead<T> where T : class
{
    public readonly string Key, Path;
    /// <summary>The writer's last post for the file (the latest over all the files of the work) when the read was started (0: none).</summary>
    public readonly long Seq;
    private readonly string[] _more;   // the work's other files (null: Path alone)
    private Func<AIReadAhead<T>> _again;   // the same read, started anew
    private bool _retried, _writerBusy, _readFailed;
    private readonly object _gate = new object();
    private bool _done;

    // the work's results (read only after Done / a TryTake that returned true)
    public bool Present;           // the file was there
    public T Value;                // Parse's result (null: absent, or Parse gave null)
    public Exception Error;        // Parse threw (the content's; the old read caught it the same way)
    public string Back;            // not null: the main thread reads the file the old way (why)
    public string Source;          // the file read (Path, or its .tmp / .old when a cut save left only that)
    public long Bytes;
    public double WriterMs, ReadMs, ParseMs;
    public int ThreadId;           // the thread the work ran on

    public bool Done { get { lock (_gate) return _done; } }

    /// <summary>The file could not be read, twice: nothing more to wait for (Error).</summary>
    public bool GaveUp { get { lock (_gate) return _done && _readFailed && _retried; } }

    private AIReadAhead(string key, string path, AIRecordWriter writer, string[] more = null) { Key = key; Path = path; _more = more; Seq = LastSeq(writer); }

    // The writer's numbers grow over all files: the largest over these files changes when any of them is posted.
    private long LastSeq(AIRecordWriter writer)
    {
        if (writer == null) return 0;
        long seq = writer.LastSeq(Path);
        if (_more != null) foreach (var p in _more) seq = Math.Max(seq, writer.LastSeq(p));
        return seq;
    }

    /// <summary>Main thread: the read starts on a pool thread (run: tests may hand another way to start it).</summary>
    public static AIReadAhead<T> Start(AIRecordWriter writer, string key, string path, Func<string, T> parse,
        int writerWaitMs = 5000, Func<string, bool> exists = null, AIReadAheadFiles.ReadText read = null, Action<Action> run = null)
    {
        var a = new AIReadAhead<T>(key, path, writer);
        a._again = () => Start(writer, key, path, parse, writerWaitMs, exists, read, run);
        exists = exists ?? File.Exists; read = read ?? AIReadAheadFiles.Disk;
        Action work = () => a.Work(writer, parse, writerWaitMs, exists, read);
        try
        {
            if (run != null) run(work);
            else ThreadPool.QueueUserWorkItem(_ => work());
        }
        catch (Exception e) { a.Finish("the read could not be started (" + e.GetType().Name + ")"); }
        return a;
    }

    /// <summary>mainfile (2026-11-16, 주스레드-파일작업): Start with the caller's own work after the writer's wait for path — a
    /// load of several files (AIBase: bases.json and, the first time, the members' memory files; AIExperience: the fight
    /// tally over events*.jsonl). Its result is Value (Present true); an exception it throws is Error and Back ("the read
    /// failed (…)": TryTake false). The work runs on the pool thread: nothing of Unity, no log.
    /// more: other files the work reads whose posts count as path's do (waited for before, refused at the take after).</summary>
    public static AIReadAhead<T> StartWork(AIRecordWriter writer, string key, string path, Func<T> work, int writerWaitMs = 5000, Action<Action> run = null, string[] more = null)
    {
        var a = new AIReadAhead<T>(key, path, writer, more);
        a._again = () => StartWork(writer, key, path, work, writerWaitMs, run, more);
        Action w = () => a.OwnWork(writer, work, writerWaitMs);
        try
        {
            if (run != null) run(w);
            else ThreadPool.QueueUserWorkItem(_ => w());
        }
        catch (Exception e) { a.Finish("the read could not be started (" + e.GetType().Name + ")"); }
        return a;
    }

    private void OwnWork(AIRecordWriter writer, Func<T> work, int writerWaitMs)
    {
        string back = null;
        try
        {
            ThreadId = Thread.CurrentThread.ManagedThreadId;
            long t0 = Stopwatch.GetTimestamp();
            bool ok = writer == null || writer.WaitOffMain(Seq, writerWaitMs);
            WriterMs = Ms(t0);
            if (!ok) { back = "the writer's wait ran out"; _writerBusy = true; }
            else
            {
                long t1 = Stopwatch.GetTimestamp();
                try { Value = work(); Present = true; }
                catch (Exception e) { Error = e; _readFailed = true; back = "the read failed (" + e.GetType().Name + ")"; }
                ReadMs = Ms(t1);
            }
        }
        catch (Exception e) { back = "the read stopped (" + e.GetType().Name + ")"; }
        Finish(back);
    }

    private static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    private void Work(AIRecordWriter writer, Func<string, T> parse, int writerWaitMs, Func<string, bool> exists, AIReadAheadFiles.ReadText read)
    {
        string back = null;
        try
        {
            ThreadId = Thread.CurrentThread.ManagedThreadId;
            long t0 = Stopwatch.GetTimestamp();
            bool ok = writer == null || writer.WaitOffMain(Seq, writerWaitMs);
            WriterMs = Ms(t0);
            if (!ok) { back = "the writer's wait ran out"; _writerBusy = true; }
            else
            {
                long t1 = Stopwatch.GetTimestamp();
                string text = null;
                try
                {
                    text = AIReadAheadFiles.ReadWhole(Path, exists, p => { string t = read(p, out long bytes); Bytes = bytes; return t; }, AICharLoad.LooksWhole, out Source);
                    Present = text != null;
                }
                catch (Exception e) { Error = e; _readFailed = true; back = "the read failed (" + e.GetType().Name + ")"; }
                ReadMs = Ms(t1);
                if (back == null && Present)
                {
                    long t2 = Stopwatch.GetTimestamp();
                    try { Value = parse(text); }
                    catch (Exception e) { Error = e; }
                    ParseMs = Ms(t2);
                }
            }
        }
        catch (Exception e) { back = "the read stopped (" + e.GetType().Name + ")"; }
        Finish(back);
    }

    private void Finish(string back)
    {
        lock (_gate) { if (back != null) Back = back; _done = true; Monitor.PulseAll(_gate); }
    }

    /// <summary>Waits until the work ended, at most timeoutMs (-1: no limit); true when it ended.</summary>
    public bool WaitDone(int timeoutMs)
    {
        long t0 = Stopwatch.GetTimestamp();
        lock (_gate)
            while (!_done)
            {
                double left = timeoutMs < 0 ? 1000 : timeoutMs - Ms(t0);
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Max(1, Math.Min(1000, left)));
            }
        return true;
    }

    /// <summary>Main thread, once a frame of a join: true = nothing more to wait for (null: no read of its own). Else the read still runs, or was
    /// started again (why).</summary>
    public static bool Settle(ref AIReadAhead<T> a, AIRecordWriter writer, out string why)
    {
        why = null;
        if (a == null) return true;
        var next = AIReadAheadFiles.After(a.Done, writer != null && a.LastSeq(writer) != a.Seq, a._writerBusy, a._readFailed, a._retried);
        if (next == AIReadAheadFiles.Next.Ready) return true;
        if (next == AIReadAheadFiles.Next.Wait) return false;
        why = a.Back ?? "written since the read ahead";
        bool retried = a._retried || next == AIReadAheadFiles.Next.Retry;
        a = a._again();
        a._retried = retried;
        return false;
    }

    /// <summary>Main thread, at the first use: true = Present / Value / Error are the file's content now (the work waited for
    /// when it was still running: waitedMs); false = read the file the old way (why).</summary>
    public bool TryTake(AIRecordWriter writer, int waitMs, out double waitedMs, out string why)
    {
        waitedMs = 0; why = null;
        if (writer != null && LastSeq(writer) != Seq) { why = "written since the read ahead"; return false; }
        if (!Done)
        {
            long t0 = Stopwatch.GetTimestamp();
            bool ended = WaitDone(waitMs);
            waitedMs = Ms(t0);
            if (!ended) { why = $"the read ahead did not end in {waitMs} ms"; return false; }
        }
        lock (_gate) { if (Back != null) { why = Back; return false; } }
        if (writer != null && LastSeq(writer) != Seq) { why = "written since the read ahead"; return false; }
        return true;
    }
}
