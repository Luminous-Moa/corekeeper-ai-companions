// Hashes and event lines shared by the observation journals.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

public static class AIScene
{
    public static string Sha256(string text)
    {
        using (var sha = SHA256.Create())
        {
            var b = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
            var sb = new StringBuilder(64);
            foreach (byte x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    /// <summary>Journal events keep the id slot empty for stats and memory checks.</summary>
    public static string EventJson(string kind, string sceneId, params KeyValuePair<string, object>[] fields)
    {
        var sb = new StringBuilder();
        sb.Append("{\"ev\":"); AISceneJson.Str(sb, kind);
        sb.Append(",\"id\":"); AISceneJson.Str(sb, sceneId);
        foreach (var f in fields)
        {
            sb.Append(','); AISceneJson.Str(sb, f.Key); sb.Append(':');
            switch (f.Value)
            {
                case null: sb.Append("null"); break;
                case string s: AISceneJson.Str(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int n: AISceneJson.Num(sb, n); break;
                case long n: AISceneJson.Num(sb, n); break;
                case float x: AISceneJson.Num(sb, x); break;
                case double x: AISceneJson.Num(sb, x); break;
                default: AISceneJson.Str(sb, Convert.ToString(f.Value, CultureInfo.InvariantCulture)); break;
            }
        }
        return sb.Append('}').ToString();
    }
    public static KeyValuePair<string, object> F(string k, object v) => new KeyValuePair<string, object>(k, v);
}

/// <summary>Window cost and unexpected recording work while scenes.off is active.</summary>
public sealed class AISceneOffStats
{
    readonly List<double> _win = new List<double>(), _snap = new List<double>(), _read = new List<double>(), _live = new List<double>();
    public long Decisions, Freezes, Queued;
    /// <summary>Record window time separately from the live providers' calculations.</summary>
    public void Add(double snapMs, double readMs, double liveCalcMs = 0)
    {
        if (_win.Count < 100000) { _win.Add(snapMs + readMs); _snap.Add(snapMs); _read.Add(readMs); _live.Add(liveCalcMs); }
        Decisions++;
    }
    public string Line(string why)
    {
        string I(long x) => x.ToString(CultureInfo.InvariantCulture);
        string P(List<double> l) => AISceneStats.Pct(l, 0.5) + "/" + AISceneStats.Pct(l, 0.95) + "/" + AISceneStats.Pct(l, 1);
        return "SCENE-STATS scenes off (" + (why ?? "") + ") decisions=" + I(Decisions) + " recording(freezes/queued)=" + I(Freezes) + "/" + I(Queued)
            + " windowMs(p50/p95/max)=" + P(_win) + " snapMs(p50/p95/max)=" + P(_snap) + " readMs(p50/p95/max)=" + P(_read)
            + " liveCalcMs(p50/p95/max)=" + P(_live);
    }
    public void Clear() { _win.Clear(); _snap.Clear(); _read.Clear(); _live.Clear(); Decisions = Freezes = Queued = 0; }
}

/// <summary>Observation, journal and writer counters for one play.</summary>
public sealed class AISceneStats
{
    private readonly object _lock = new object();
    public long Events, Bytes, Dropped, Errors;
    private readonly List<double> _writeMs = new List<double>();
    private readonly List<double> _snapMs = new List<double>(), _readMs = new List<double>(), _windowMs = new List<double>();
    private readonly List<double> _hookMs = new List<double>();
    private readonly System.Diagnostics.Stopwatch _since = System.Diagnostics.Stopwatch.StartNew();
    private double _busyMs;
    public long GcStart = -1, GcEnd = -1, JournalEntries, JournalHistory, TileEntries, TileHistory;
    private readonly List<double> _obsMs = new List<double>();
    public double HooksAllMs = -1;
    public string FieldTop = "";
    // S0 user play: observations whose recording took over 5 ms (the hitch criterion; SCENE-SLOW lines stop at 20)
    public long ObsOver5;
    public void Observation(double ms) { lock (_lock) { if (_obsMs.Count < 100000) _obsMs.Add(ms); if (ms > 5) ObsOver5++; } }
    public void StartPlay() { lock (_lock) { _since.Restart(); _busyMs = 0; } }
    public long CacheChecks, CacheMismatch;
    public void CacheCounters(long checks, long mismatch) { lock (_lock) { CacheChecks = checks; CacheMismatch = mismatch; } }
    // 2차 수정: state field captures written split into entries, and fields cut at the hard cap (truncated(field))
    public long StateSplit, StateTruncated;
    public void SplitCounters(long split, long truncated) { lock (_lock) { StateSplit = split; StateTruncated = truncated; } }
    public void Hook(double ms) { lock (_lock) { if (_hookMs.Count < 100000) _hookMs.Add(ms); } }
    public void Busy(double ms) { lock (_lock) _busyMs += ms; }
    public void JournalSizes(long entries, long history, long tileEntries, long tileHistory)
    {
        lock (_lock) { JournalEntries = entries; JournalHistory = history; TileEntries = tileEntries; TileHistory = tileHistory; }
    }
    string M2Text()
    {
        string I(long x) => x.ToString(CultureInfo.InvariantCulture);
        double wall = _since.Elapsed.TotalMilliseconds;
        return " hookMs(p50/p95/max)=" + Pct(_hookMs, 0.5) + "/" + Pct(_hookMs, 0.95) + "/" + Pct(_hookMs, 1)
            + " writerBusy=" + AIFmt.F(wall > 0 ? 100.0 * _busyMs / wall : 0, 2) + "% (" + AIFmt.F(_busyMs, 0) + " ms of " + AIFmt.F(wall / 1000.0, 0) + " s)"
            + " gcMB(start/end)=" + (GcStart < 0 ? "-" : AIFmt.F(GcStart / 1048576.0, 1)) + "/" + (GcEnd < 0 ? "-" : AIFmt.F(GcEnd / 1048576.0, 1))
            + " journalLive(entries/history)=" + I(JournalEntries) + "/" + I(JournalHistory) + " tileLive(entries/history)=" + I(TileEntries) + "/" + I(TileHistory)
            + " obsRecMs(n p50/p95/max)=" + I(_obsMs.Count) + " " + Pct(_obsMs, 0.5) + "/" + Pct(_obsMs, 0.95) + "/" + Pct(_obsMs, 1)
            + " obsOver5ms=" + I(ObsOver5)
            + " liveCalcMs(p50/p95/max)=" + Pct(_liveCalcMs, 0.5) + "/" + Pct(_liveCalcMs, 0.95) + "/" + Pct(_liveCalcMs, 1)
            + " warmMs(n p50/p95/max)=" + I(_warmMs.Count) + " " + Pct(_warmMs, 0.5) + "/" + Pct(_warmMs, 0.95) + "/" + Pct(_warmMs, 1)
            + " warmOver5ms=" + I(WarmOver5) + " warmDone=" + I(WarmDone)
            + " hooksAllMs=" + (HooksAllMs < 0 ? "-" : AIFmt.F(HooksAllMs, 1) + " (" + AIFmt.F(wall > 0 ? HooksAllMs * 1000.0 / wall : 0, 3) + " ms/s)")
            + " fieldTop=[" + FieldTop + "]"
            + " cacheCheck(checks/mismatch)=" + I(CacheChecks) + "/" + I(CacheMismatch)
            + " stateSplit=" + I(StateSplit) + " truncated=" + I(StateTruncated);
    }
    public void Write(double ms) { lock (_lock) { if (_writeMs.Count < 100000) _writeMs.Add(ms); } }

    /// <summary>One preparation's read-window cost (main thread): snapshot capture, reads, both together; and apart from
    /// them (S0 final review F1) the providers' own time at first reads (liveCalcMs: the game's calculation, not the recording).</summary>
    public void Window(double snapMs, double readMs, double liveCalcMs = 0)
    {
        lock (_lock) { if (_snapMs.Count < 100000) { _snapMs.Add(snapMs); _readMs.Add(readMs); _windowMs.Add(snapMs + readMs); _liveCalcMs.Add(liveCalcMs); } }
    }
    private readonly List<double> _liveCalcMs = new List<double>();

    // S0 final review F2: the recording's warm-up before an agent's first capture (its state, memory and view tiles read
    // over frames ahead, AIWState.Warm): per frame slice, its count over 5 ms, and completion count
    private readonly List<double> _warmMs = new List<double>();
    public long WarmOver5, WarmDone;
    public void WarmSlice(double ms) { lock (_lock) { if (_warmMs.Count < 100000) _warmMs.Add(ms); if (ms > 5) WarmOver5++; } }
    public void WarmFinished() { lock (_lock) WarmDone++; }

    // S0w: the wide snapshot's main-thread cost per preparation (all, state fields, memory journal, view tiles), the view
    // size, the first tile reads outside it; the journals' lines and bytes; the memory journal's counters (since the mod
    // started: changes, completeness checks, mismatches found by them, resyncs after a load; tile changes)
    public long TileLines, MemLines, StateLines, CalcLines, JournalBytes, JournalDropped, ViewTiles, TileFirstReads;
    public long MemChanges, MemChecks, MemCheckMismatch, MemResyncs, TileChanges;
    private readonly List<double> _wideMs = new List<double>(), _stateMs = new List<double>(), _memMs = new List<double>(), _tileMs = new List<double>();
    public void Wide(double all, double state, double mem, double tiles, int viewTiles, int firstReads)
    {
        lock (_lock)
        {
            if (_wideMs.Count < 100000) { _wideMs.Add(all); _stateMs.Add(state); _memMs.Add(mem); _tileMs.Add(tiles); }
            ViewTiles += viewTiles; TileFirstReads += firstReads;
        }
    }
    // S0 live run: the scene writer's time per observation (the S and M fields' texts and the journals' revisions)
    private readonly List<double> _capBgMs = new List<double>();
    public void CapBg(double ms) { lock (_lock) { if (_capBgMs.Count < 100000) _capBgMs.Add(ms); } }
    public void MemCounters(long changes, long checks, long mismatch, long resyncs, long tileChanges)
    {
        lock (_lock) { MemChanges = changes; MemChecks = checks; MemCheckMismatch = mismatch; MemResyncs = resyncs; TileChanges = tileChanges; }
    }
    string WideText()
    {
        string I(long x) => x.ToString(CultureInfo.InvariantCulture);
        return " wideMs(p50/p95/max)=" + Pct(_wideMs, 0.5) + "/" + Pct(_wideMs, 0.95) + "/" + Pct(_wideMs, 1)
            + " stateMs(p50/p95)=" + Pct(_stateMs, 0.5) + "/" + Pct(_stateMs, 0.95) + " memMs(p50/p95/max)=" + Pct(_memMs, 0.5) + "/" + Pct(_memMs, 0.95) + "/" + Pct(_memMs, 1)
            + " tileMs(p50/p95)=" + Pct(_tileMs, 0.5) + "/" + Pct(_tileMs, 0.95)
            + " journal(tile/mem/calc lines, bytes, dropped)=" + I(TileLines) + "/" + I(MemLines) + "/" + I(CalcLines) + " " + I(JournalBytes) + " " + I(JournalDropped)
            + " viewTiles=" + I(ViewTiles) + " tileFirstReads=" + I(TileFirstReads)
            + " memjournal(changes/checks/mismatch/resyncs)=" + I(MemChanges) + "/" + I(MemChecks) + "/" + I(MemCheckMismatch) + "/" + I(MemResyncs) + " tileChanges=" + I(TileChanges)
            + " capBgMs(n p50/p95/max)=" + I(_capBgMs.Count) + " " + Pct(_capBgMs, 0.5) + "/" + Pct(_capBgMs, 0.95) + "/" + Pct(_capBgMs, 1) + " stateLines=" + I(StateLines);
    }

    internal static string Pct(List<double> l, double p)
    {
        if (l.Count == 0) return "-";
        var c = new List<double>(l); c.Sort();
        return AIFmt.F(c[Math.Min(c.Count - 1, (int)Math.Floor(p * (c.Count - 1) + 0.5))], 3);
    }

    public string Line()
    {
        lock (_lock)
        {
            string I(long x) => x.ToString(CultureInfo.InvariantCulture);
            return "SCENE-STATS events=" + I(Events) + " bytes=" + I(Bytes)
                + " dropped=" + I(Dropped) + " errors=" + I(Errors)
                + " writeMs(p50/p95/max)=" + Pct(_writeMs, 0.5) + "/" + Pct(_writeMs, 0.95) + "/" + Pct(_writeMs, 1)
                + " windowMs(p50/p95/max)=" + Pct(_windowMs, 0.5) + "/" + Pct(_windowMs, 0.95) + "/" + Pct(_windowMs, 1)
                + " snapMs(p50/p95)=" + Pct(_snapMs, 0.5) + "/" + Pct(_snapMs, 0.95) + " readMs(p50/p95)=" + Pct(_readMs, 0.5) + "/" + Pct(_readMs, 0.95)
                + WideText() + M2Text();
        }
    }
}
