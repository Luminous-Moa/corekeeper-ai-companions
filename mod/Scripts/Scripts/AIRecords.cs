// AIRecords — the mod's side of the record writer (Core/AIRecordWriter.cs; 2026-11-13 기록쓰기분리,
// work/2026-11/2026-11-13-기록쓰기분리/impl-1.md). events.jsonl, goals.jsonl, exp_state.json (ExpRecorder), memory.json
// (AIMemory), known.json (AIKnowledge), travel-memory.json (AITravel) and the character file AIPlayers/<world>/<name>.json
// (AICharacterStore, charsave 2026-11-14) are posted to one writer thread; the main thread
// only builds the strings. Here:
// - Writer: the shared writer (first use hooks Application.quitting: what is queued is written before the game exits).
// - Prof: the frame profiler sections of the main thread's part (exp.event, exp.goals, exp.state, rec.wait).
// - WaitPath / WaitUnder: a blocking wait before the mod reads such a file again (a world change, a load, the first
//   fight tally read); timed as rec.wait, and a wait over 20 ms is a HITCH note ("slow io rec.wait …").
// - Flush: leaving a world (AIPlayerSpikeMod.DisposeThinWorld, 5 s at most) and the mod's shutdown (after DisposeAll, 3 s +
//   1 s join). After one wait ran out, the writer makes the next waits of 30 s short (200 ms) (구현 2, review 7) — but not
//   these flushes and the character file's join wait any more (charsave 구현 2, review F3: the leaving's character save is
//   kept over a short stall; with a disk stuck for long, each AI leaving waits its full 5 s).
// - Pump: once a frame, the writer's notes (rotation lines, slow writes, failures) into the log.
// - WindowLine: the writer's 30 s line (EXPWRITER, after the PERF line).
using System;
using System.Diagnostics;
using UnityEngine;

public static class AIRecords
{
    private static bool _quitHooked;
    public const double SlowNoteMs = 20;

    public static AIRecordWriter Writer
    {
        get
        {
            var w = AIRecordWriter.Shared;
            if (!_quitHooked)
            {
                _quitHooked = true;
                try { Application.quitting += () => Flush("quit", 3000); } catch { }
            }
            if (w.OnPostLock == null)
            {
                // waitdiag (wait-frames.md 5절 5): the time to enter the writer's lock, on the main thread, as rec.post
                int main = System.Threading.Thread.CurrentThread.ManagedThreadId;
                w.OnPostLock = ms => { if (System.Threading.Thread.CurrentThread.ManagedThreadId == main) AIFrameProf.Add(RecPostId, ms); };
            }
            return w;
        }
    }
    private static int _recPostId = -1;
    private static int RecPostId => _recPostId >= 0 ? _recPostId : (_recPostId = AIFrameProf.Id("rec.post"));

    public static readonly Action<string, double> Prof = (name, ms) => AIFrameProf.Add(name, ms);

    private static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    private static void Waited(long t0, bool ok, string what)
    {
        double ms = Ms(t0);
        AIFrameProf.Add("rec.wait", ms);
        if (ms > SlowNoteMs) AIFrameProf.Note($"slow io rec.wait {ms:F0}ms {what}");
        if (!ok) AIPlayerSpikeMod.Log($"RECWRITE: waited {ms:F0} ms for the writer ({what}) and went on before it finished (queue {Writer.Queued})");
    }

    // before a read of this file; false when the time ran out first (charsave: AICharacterStore.Prepare then never reads the
    // file: the data in memory or not joining). full: the short wait after a timeout does not apply (the character file's join)
    public static bool WaitPath(string path, string what, int timeoutMs = 5000, bool full = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        bool ok = Writer.WaitPath(path, timeoutMs, full);
        Waited(t0, ok, what);
        // 구현 2: a replace cut by a crash (or a failed one whose put-back failed) can leave the file only as <file>.old
        try
        {
            // review R2: only after the wait finished (after a timeout the writer may be swapping this very file)
            if (ok && path != null && !System.IO.File.Exists(path) && System.IO.File.Exists(path + ".old"))
            {
                // charsave 구현 3 (review G1): a whole .tmp beside the .old is the newer save (ReplaceFile moved the original
                // aside and the new file stayed .tmp): that one goes in (the .old is replaced or removed by the next save)
                string tmpText = null;
                if (System.IO.File.Exists(path + ".tmp")) { try { tmpText = System.IO.File.ReadAllText(path + ".tmp", System.Text.Encoding.UTF8); } catch { tmpText = null; } }
                string from = AICharLoad.PutBackFrom(true, tmpText != null, tmpText);
                System.IO.File.Move(path + from, path);
                AIPlayerSpikeMod.Log($"RECWRITE: {System.IO.Path.GetFileName(path)} was missing; put back from {System.IO.Path.GetFileName(path)}{from} ({what})");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"RECWRITE: putting {path}.old back failed", e); }
        return ok;
    }

    // before reads of this folder's files
    public static void WaitUnder(string dir, string what, int timeoutMs = 5000)
    {
        long t0 = Stopwatch.GetTimestamp();
        bool ok = Writer.WaitUnder(dir, timeoutMs);
        Waited(t0, ok, what);
    }

    // everything queued is written (leaving a world, shutdown, quit); one line when it took long or did not finish. Its only
    // callers are those three (DisposeThinWorld, the quit hook, Stop): charsave 구현 2 (review F3) — always its full time, also
    // within the short-wait window after another wait ran out (the leaving's character save must not be cut to 200 ms)
    public static void Flush(string why, int timeoutMs = 5000)
    {
        try
        {
            long t0 = Stopwatch.GetTimestamp();
            int queued = Writer.Queued;
            bool ok = Writer.Flush(timeoutMs, full: true);
            double ms = Ms(t0);
            if (!ok || ms > SlowNoteMs) AIPlayerSpikeMod.Log($"RECWRITE: flush ({why}) {(ok ? "done" : "NOT finished")} in {ms:F0} ms ({queued} queued)");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"RECWRITE: flush ({why}) failed", e); }
        try { AIMemSql.Flush(why, timeoutMs); } catch (Exception e) { AIPlayerSpikeMod.LogError($"MEMSQL: flush ({why}) failed", e); }   // 기억 통합 SQLite (on by default): nothing with memsql.off
    }

    // mod shutdown: written, then the thread ends (a later post starts it again)
    public static void Stop(string why)
    {
        Flush(why, 3000);
        try { Writer.Stop(1000); } catch (Exception e) { AIPlayerSpikeMod.LogError("RECWRITE: stop failed", e); }
        AIMemSql.Stop(why);   // 기억 통합 SQLite (on unless memsql.off): the database writer ends and closes its connection (nothing with memsql.off)
    }

    public static void Pump()
    {
        Writer.Pump(m => AIPlayerSpikeMod.Log(m));
        AIMemSql.Pump();   // 기억 통합 SQLite (on by default): nothing with memsql.off
    }

    public static string WindowLine() => Writer.WindowLine();
}
