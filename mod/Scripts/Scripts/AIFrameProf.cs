// AIFrameProf — which mod work ran in a long frame (전투-선택지정비 3-지연.md, 2026-11-09; user: "렉" = the game screen
// stutters, and is it the mod, and which part). Always on, cheap: named sections add their milliseconds to this frame's
// table (a Stopwatch timestamp pair each; inclusive, so a nested section is also inside its parent). Once a frame
// (AIPerf.Frame, the end of the mod's Update) this frame's table is compared with the time since the previous end (a
// Stopwatch; 6-끊김수정.md — Unity's unscaledDeltaTime came a frame late). A frame longer than HitchMs gets one HITCH line: the frame,
// the mod's own share (the per-AI ticks + the UI frames), GC collections in that frame, the largest sections, each AI's
// state (preparation running, upper-LLM report on the way) and short notes (a slow
// preparation step with its phase). The 30 s PERF line gets the window's hitch counts.
// The upper LLM runs in the bridge (another process); what it costs in the game is its report building and answer
// handling, which are the "planner" sections.
using System;
using System.Collections.Generic;
using System.Diagnostics;

public static class AIFrameProf
{
    public const float HitchMs = 50f;
    const int MaxSections = 320, MaxNotes = 6, MaxAgents = 8;   // 구현 3: 96 -> 160 (rp.*, pa.*, exp.* sections); 모드성능2 R0: -> 224 (the sub-sections)

    static readonly Dictionary<string, int> _ids = new Dictionary<string, int>(StringComparer.Ordinal);
    static readonly string[] _names = new string[MaxSections];
    static readonly bool[] _top = new bool[MaxSections];
    static int _count;
    sealed class FrameTable
    {
        public readonly double[] ms = new double[MaxSections];
        public readonly double[] max = new double[MaxSections];
        public readonly int[] n = new int[MaxSections];
        public readonly long[] bytes = new long[MaxSections];   // 모드성능2 R0 G0: bytes allocated inside (AllocSource; inclusive like ms)
        public readonly long[] self = new long[MaxSections];   // the part of bytes outside the sections nested in it
        public readonly int[] an = new int[MaxSections];   // the calls whose bytes were asked for (Add gives time only)
        public readonly List<string> notes = new List<string>(MaxNotes);
        public readonly string[] agent = new string[MaxAgents];
        public readonly bool[] prep = new bool[MaxAgents], plan = new bool[MaxAgents];
        public int agents, logLines, logChars;
        public void Clear()
        {
            Array.Clear(ms, 0, _count); Array.Clear(max, 0, _count); Array.Clear(n, 0, _count); Array.Clear(bytes, 0, _count); Array.Clear(self, 0, _count); Array.Clear(an, 0, _count);
            notes.Clear(); agents = 0; logLines = 0; logChars = 0;
        }
    }
    static FrameTable _cur = new FrameTable(), _prev = new FrameTable();
    static int _g0, _g1, _g2;
    static bool _gcInit;
    // the 30 s window (PERF line)
    static int _wHitch, _wModHeavy, _wGc;
    static float _lastHitchLog = -10f;
    // 가방상자 실기결함 8: the watched sections' window (AIPerfWatch): their section ids, read at every frame end (a few adds)
    static readonly AIPerfWatch _watch = new AIPerfWatch();
    static int[] _watchIds;
    static int _hitchesSinceLine;

    // The current decision-preparation phase (AIBrain marks it; a slow step is said with it).
    public static string Phase = "";

    // 모드성능 S0 (설계 2026-11-23, 3-① / 6절): the frame period (median of the last 120 frame times, fed by AIPerf.Frame), the
    // BUDGET line's 30 s window (the preparations' use per frame, missed vsyncs, the scheduler's waits) and the whole route
    // searches run in one call outside a preparation's slices, by call site (AITunnel.Plan: the PLAN-SYNC 30 s line; one of
    // PlanSyncNoteMs or more is also a note of its frame's HITCH line)
    public static readonly AIFramePeriod Period = new AIFramePeriod();
    public static readonly AIBudgetWindow Budget = new AIBudgetWindow();
    public static readonly AISiteTally PlanSync = new AISiteTally();
    public const double PlanSyncNoteMs = 10.0;
    public static void PlanSyncAdd(string file, int line, double ms)
    {
        string site = AISiteTally.SiteOf(file, line);
        PlanSync.Add(site, ms);
        if (ms >= PlanSyncNoteMs) Note($"tunnel.plan {ms:F1}ms at {site}");
    }
    // the PLAN-SYNC line of the window (null when no sync search ran) and a fresh window
    public static string PlanSyncLineAndReset(float secs)
    {
        if (PlanSync.N == 0) return null;
        string s = $"PLAN-SYNC {secs:F0}s: {PlanSync.Line()}";
        PlanSync.Clear();
        return s;
    }

    public static int Id(string name, bool top = false)
    {
        if (_ids.TryGetValue(name, out int i)) { if (top) _top[i] = true; return i; }   // a name first registered by the PERF watch list stays a top section once Top() names it
        if (_count >= MaxSections) return MaxSections - 1;
        i = _count++; _ids[name] = i; _names[i] = name; _top[i] = top;
        return i;
    }

    public struct Scope : IDisposable
    {
        readonly int _i; readonly long _t0, _a0, _outerNested; readonly int _g0;
        public Scope(int i)
        {
            _i = i;
            var a = _scopeAlloc;
            _outerNested = a != null ? _nestedBytes : 0; if (a != null) _nestedBytes = 0; _a0 = a != null ? a() : 0; _g0 = a != null ? GC.CollectionCount(0) : 0;
            _t0 = Stopwatch.GetTimestamp();
        }
        public void Dispose() => Close(_i);
        internal void Close(int _i)
        {
            double ms = (Stopwatch.GetTimestamp() - _t0) * 1000.0 / Stopwatch.Frequency;
            var f = _cur; f.ms[_i] += ms; f.n[_i]++; if (ms > f.max[_i]) f.max[_i] = ms;
            var a = _scopeAlloc;
            if (a != null) { long d = AIAllocMeter.Delta(_a0, a(), _g0, GC.CollectionCount(0)); if (d > 0) { f.bytes[_i] += d; f.self[_i] += Math.Max(0, d - _nestedBytes); _nestedBytes = d; } f.an[_i]++; _nestedBytes += _outerNested; }
        }
    }

    // bytes of the sections already closed inside the open one (main thread, like the table)
    static long _nestedBytes;
    // Separate counters for per-scope sampling (_scopeAlloc) and frame-end GCSTAT fallback (_frameFallbackAlloc).
    static Func<long> _scopeAlloc;
    static Func<long> _frameFallbackAlloc;
    public static string AllocSource { get; private set; }
    public static string ScopeAllocSource { get; private set; }
    public static string AllocNote { get; private set; } = "";
    static bool _allocPicked;
    static Func<long> ThreadCounter()
    {
        try
        {
            var m = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, Type.EmptyTypes, null);
            return m == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), m);
        }
        catch (Exception) { return null; }
    }
    static readonly Func<long> HeapUsed = () => GC.GetTotalMemory(false);
    public static Func<bool> ScopeHeapCheck;
    static bool ScopeHeapEnabled()
    {
        try { return ScopeHeapCheck != null && ScopeHeapCheck(); }
        catch { return false; }
    }
    internal static void PickAlloc(bool force = false)
    {
        if (_allocPicked && !force) return;
        _allocPicked = true;
        var thread = ThreadCounter();
        const int probe = 65536;
        long moved = 0;
        try { if (thread != null) { long t0 = thread(); var junk = new byte[probe]; moved = thread() - t0; GC.KeepAlive(junk); } } catch (Exception) { thread = null; }
        long ns = -1;
        try { var sw = Stopwatch.StartNew(); long x = 0; for (int i = 0; i < 200; i++) x += GC.GetTotalMemory(false) & 1; ns = (long)(sw.Elapsed.TotalMilliseconds * 1e6 / 200); GC.KeepAlive(x); } catch (Exception) { ns = -1; }
        string picked = AIAllocMeter.Pick(thread == null ? -1 : moved, ns, probe);
        bool detail = ScopeHeapEnabled(), scopeHeap = picked == "heap" && detail;
        AIAllocMeter.ResolveSources(picked, scopeHeap, out string scopeSrc, out string frameSrc, out string noteLabel);
        AllocSource = frameSrc;
        ScopeAllocSource = scopeSrc;
        AllocDetail = scopeSrc != null && detail;
        _scopeAlloc = scopeSrc == "thread" ? thread : scopeSrc == "heap" ? HeapUsed : null;
        _frameFallbackAlloc = frameSrc == "thread" ? thread : frameSrc == "heap" ? HeapUsed : null;
        AllocNote = $"alloc={noteLabel} (thread counter {(thread == null ? "none" : $"moved {moved} of {probe}")}, heap read {ns} ns)";
    }
    // the frame's allocation from the caller (AIPerf: Unity's frame allocation recorder) when it has one; null: from AllocSource
    public static Func<long> FrameAlloc;
    public static string FrameAllocSource;
    public static Func<string> HitchRecorders;
    internal static string HitchRecordersField()
    {
        var fn = HitchRecorders;
        if (fn == null) return "";
        try { return fn() ?? ""; } catch (Exception) { return ""; }
    }
    static long _frameA0 = -1; static int _frameAg = -1;
    public static readonly AISectionWindow Sections = new AISectionWindow(MaxSections);
    public static readonly AIGcWindow Gc = new AIGcWindow();
    // 모드성능2 R0 P7: the preparation steps by size band (AIBrain.StepTimed), the tail of the BUDGET line
    public static readonly AIStepBands Steps = new AIStepBands();
    public static string SectionsLineAndReset(float secs) => Sections.LineAndReset(secs, _count, _names, _top, ScopeAllocSource);
    // the switch file asked for the sections' bytes at the start, and there is a counter for them
    public static bool AllocDetail { get; private set; }
    // the ALLOC line of the window, before SectionsLineAndReset clears it; null without the switch
    public static string AllocLine(float secs) => !AllocDetail ? null : Sections.AllocLine(secs, _count, _names, ScopeAllocSource);
    public static string GcLineAndReset(float secs)
    {
        long used = -1; try { used = GC.GetTotalMemory(false); } catch (Exception) { }
        return Gc.LineAndReset(secs, FrameAlloc != null ? FrameAllocSource ?? "recorder" : AllocSource, used);
    }
    // using (AIFrameProf.S("observe")) { ... }
    public static Scope S(string name) => new Scope(Id(name));
    public static Scope Top(string name) => new Scope(Id(name, true));
    // a part of a section measured only with the ALLOC detail (nothing otherwise): "<group>:<part>"
    public static DetailScope D(string group, string part) => AllocDetail ? new DetailScope(DetailId(group, part)) : default;
    public struct DetailScope : IDisposable
    {
        readonly bool _on; Scope _s;
        public DetailScope(int i) { _s = new Scope(i); _on = true; }
        public void Dispose() { if (_on) _s.Dispose(); }
    }
    // The same for a step whose phase is known only at its end: named by the phase it ended in, "<from>><to>" when it began in another.
    public static DetailStep Step() => AllocDetail ? new DetailStep(true) : default;
    public struct DetailStep
    {
        readonly bool _on; Scope _s;
        public DetailStep(bool on) { _s = new Scope(0); _on = on; }
        public void End(string group, string from = null) { if (_on) _s.Close(DetailId(group, Phase, from)); }
    }
    static readonly Dictionary<(string, string, string), int> _detailIds = new Dictionary<(string, string, string), int>();
    static int DetailId(string group, string part, string from = null)
    {
        if (from == part) from = null;
        var key = (group, part ?? "-", from ?? "");
        if (!_detailIds.TryGetValue(key, out int i)) _detailIds[key] = i = Id(group + ":" + (from == null ? "" : from + ">") + key.Item2);
        return i;
    }

    public static void Add(string name, double ms) => Add(Id(name), ms);
    public static void Add(int i, double ms)
    {
        var f = _cur; f.ms[i] += ms; f.n[i]++; if (ms > f.max[i]) f.max[i] = ms;
    }

    public static void Note(string note)
    {
        if (_cur.notes.Count < MaxNotes) _cur.notes.Add(note);
    }

    public static void Logged(int chars) { _cur.logLines++; _cur.logChars += chars; }

    // waitdiag (wait-frames.md 5절 4): "ecs.first" = the first position read (AIBody.Pos: GetComponentData<LocalTransform>,
    // which completes the jobs that write LocalTransform) of each AI's tick. Open before each AI's tick, closed after it; the
    // first AI of the frame takes the sync, so its share shows as the section's max.
    static bool _ecsFirstOpen; static int _ecsFirstId = -1;
    public static bool EcsFirstPending => _ecsFirstOpen;
    public static void EcsFirstOpen(bool open) => _ecsFirstOpen = open;
    public static Scope EcsFirst() { _ecsFirstOpen = false; if (_ecsFirstId < 0) _ecsFirstId = Id("ecs.first"); return new Scope(_ecsFirstId); }

    // each AI's state at the end of its tick this frame
    public static void AgentState(string name, bool preparing, bool plannerOnTheWay)
    {
        var f = _cur; if (f.agents >= MaxAgents) return;
        int k = f.agents++;
        f.agent[k] = name; f.prep[k] = preparing; f.plan[k] = plannerOnTheWay;
    }

    // Once a frame at the end of the mod's Update. Returns the HITCH line to log, or null.
    // 6-끊김수정.md (2026-11-09): the frame length is measured here, end of the mod's Update to the next end (a Stopwatch),
    // and compared with THIS frame's table — the mod work of this Update lies inside that interval. Unity's
    // unscaledDeltaTime (unityDtMs, kept in the line) follows the presented frames and came one frame late: in the
    // retest2 run 138 of 143 HITCH lines paired a long frame with the next frame's small table ("outside the mod") while
    // the PERF windows' worst frame was the mod's tick (158.3 vs 153.6 ms).
    // 검수 S1: FrameEnd runs only while hosted; when the previous end was not the frame just before (menus, loading), the
    // interval is not one frame and no HITCH is made of it.
    static long _lastEnd;
    static long _lastHeapBytes = -1;
    // 기록쓰기분리 구현 3 (report-stall.md 권고 2·3): the main thread's CPU time and the process's page faults at the last frame end
    // (AISysProbe; -1 when not readable): a long frame with little CPU and many faults waited on memory, not on work
    static double _lastCpu = -1; static long _lastPf = -1;
    static int _lastEndFrame = -10;
    // waitdiag (2026-11-14, wait-frames.md 5절 1·2): the wait probe's snapshot at this frame end and the last one (struct
    // fields: no allocation per frame); the HITCH line gets their differences (AIWaitProbe.Fields) only when it is written
    static AIWaitSnap _waitPrev, _waitNow;
    static bool _waitInit;
    public static string FrameEnd(float now, float unityDtMs)
    {
        PickAlloc();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long heapNow = -1;
        try { heapNow = GC.GetTotalMemory(false); } catch (Exception) { }
        double cpuNow = AISysProbe.ThreadCpuMs();
        long pfNow = AISysProbe.Memory(out long pfRead, out _) ? pfRead : -1;
        if (!_waitInit) AIWaitProbe.StartCalibration();
        if (!_waitInit) AIHardFaults.Start();   // 검수 M2: the 1 s sample of this process's hard faults (thread pool)
        AIWaitProbe.Main.Take(ref _waitNow);
        double dCpu = _lastCpu >= 0 && cpuNow >= 0 ? cpuNow - _lastCpu : -1;
        long dPf = _lastPf >= 0 && pfNow >= 0 ? (long)(uint)(pfNow - _lastPf) : -1L;
        _lastCpu = cpuNow; _lastPf = pfNow;
        long ts = Stopwatch.GetTimestamp();
        int frame = UnityEngine.Time.frameCount;
        bool discontinuous = _lastEnd == 0 || _lastEndFrame != frame - 1;
        float dtMs = discontinuous ? 0f : (float)((ts - _lastEnd) * 1000.0 / Stopwatch.Frequency);
        if (discontinuous) _lastHeapBytes = -1;
        long prevEnd = _lastEnd;   // 재검수 R-M1: the frame's start (the HITCHPF line's window must cover [prevEnd, ts])
        _lastEnd = ts; _lastEndFrame = frame;
        string line = null;
        var f = _cur;
        if (_gcInit && dtMs > HitchMs)
        {
            double mod = 0; for (int i = 0; i < _count; i++) if (_top[i]) mod += f.ms[i];
            // GC counts are read at frame ends, so a collection in the long frame shows in this difference
            int d0 = g0 - _g0, d1 = g1 - _g1, d2 = g2 - _g2;
            _wHitch++; if (mod >= dtMs * 0.5) _wModHeavy++; if (d0 + d1 + d2 > 0) _wGc++;
            if (now - _lastHitchLog >= 0.25f || mod >= dtMs * 0.5)   // at most 4 lines a second unless the mod made it
            {
                _lastHitchLog = now;
                var order = new List<int>();
                for (int i = 0; i < _count; i++) if (f.ms[i] >= 0.5) order.Add(i);
                order.Sort((a, b) => f.ms[b].CompareTo(f.ms[a]));
                var top = new List<string>();
                for (int j = 0; j < order.Count && j < 10; j++)
                {
                    int i = order[j];
                    top.Add(f.n[i] > 1 ? $"{_names[i]} {f.ms[i]:F1}(x{f.n[i]}, max {f.max[i]:F1})" : $"{_names[i]} {f.ms[i]:F1}");
                }
                var ag = new List<string>();
                for (int k = 0; k < f.agents; k++)
                    ag.Add($"{f.agent[k]}: prep {(f.prep[k] ? "running" : "none")}, planner {(f.plan[k] ? "on the way" : "none")}");
                string atNow = DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);   // the probe's at= (HITCHPF joins by it)
                line = $"HITCH frame {dtMs:F1}ms: mod {mod:F1}ms, outside the mod {Math.Max(0, dtMs - mod):F1}ms; GC gen0+{d0} gen1+{d1} gen2+{d2}; log {f.logLines} lines {f.logChars} chars"
                    + $"{(_hitchesSinceLine > 0 ? $"; {_hitchesSinceLine} more hitch(es) since the last line" : "")}"
                    + (dCpu >= 0 ? $"; main thread cpu {dCpu:F1}ms" : "") + (dPf >= 0 ? $"; page faults +{dPf}" : "")   // 구현 3: before " | sections" (frame-hitch/hitch.mjs reads past it)
                    + (_waitInit ? AIWaitProbe.Fields(in _waitPrev, in _waitNow, AIWaitProbe.CyclesPerMs, atNow) : "")   // waitdiag: "; probe main=… at=…", also before " | sections"
                    + (_waitInit ? AIWaitProbe.PagingFields(in _waitPrev, in _waitNow) : "") + AIHardFaults.Field() + HitchRecordersField()   // goals.check 대기 5.2: "; sys hard-fault reads +N pages +M" (the machine's hard faults); 검수 M2: "; proc hard faults +N in 1.0s, 0.4s old" (this process, all its threads: the last 1 s sample window, which ENDED x s before this line — it may lie before the frame; the HITCHPF line has the window covering it)
                    + (_lastHeapBytes >= 0 && heapNow >= 0 ? $"; heap {_lastHeapBytes / 1048576.0:F1}->{heapNow / 1048576.0:F1}MB" : "")
                    + $" | sections: {(top.Count == 0 ? "-" : string.Join(", ", top))}"
                    + $" | AIs: {(ag.Count == 0 ? "-" : string.Join("; ", ag))}"
                    + $"{(f.notes.Count > 0 ? " | notes: " + string.Join("; ", f.notes) : "")}"
                    + $" | unity dt {unityDtMs:F1}ms";
                _hitchesSinceLine = 0;
                if (_waitInit) PfKeep(prevEnd, ts, dtMs, atNow);   // 재검수 R-M1: the covering window comes with a later sample (TakeHitchFaults)
            }
            else _hitchesSinceLine++;
        }
        // 모드성능2 R0: the 30 s windows of the sections (SECTIONS) and of the collections and the allocation (GCSTAT)
        Sections.AddFrame(_count, f.ms, f.n, f.bytes, f.self, f.an);
        if (_gcInit && dtMs > 0)
        {
            long fa = -1;
            if (FrameAlloc != null) { try { fa = FrameAlloc(); } catch (Exception) { fa = -1; } }
            else if (_frameFallbackAlloc != null)
            {
                long a1 = _frameFallbackAlloc == HeapUsed ? heapNow : _frameFallbackAlloc();
                fa = _frameA0 < 0 || a1 < 0 ? -1 : AIAllocMeter.Delta(_frameA0, a1, _frameAg, g0);
                _frameA0 = a1; _frameAg = g0;
            }
            Gc.Frame(now, dtMs, g0 - _g0, fa);
        }
        if (_watchIds == null) { _watchIds = new int[AIPerfWatch.Watched.Length]; for (int k = 0; k < _watchIds.Length; k++) _watchIds[k] = Id(AIPerfWatch.Watched[k]); }
        for (int k = 0; k < _watchIds.Length; k++) { int i = _watchIds[k]; if (f.n[i] > 0) _watch.Add(k, f.n[i], f.ms[i], f.max[i]); }
        _lastHeapBytes = heapNow;
        _g0 = g0; _g1 = g1; _g2 = g2; _gcInit = true;
        _waitPrev = _waitNow; _waitInit = true;
        // the next frame writes into a cleared table (_prev keeps this one for nothing else now)
        var t = _prev; _prev = _cur; _cur = t; _cur.Clear();
        return line;
    }

    // 재검수 R-M1 (downlog-review.md): the HITCH frames waiting for the first proc hard fault sample after their end. That
    // sample and the last one before the frame's start make the window covering the frame: one "HITCHPF at=<the HITCH's at=>
    // frame Xms: proc hard faults +N over Ys covering it (…)" line (AIHardFaults.CoverLine), logged by the caller of
    // TakeHitchFaults once a frame. Nothing waits: one compare a frame; one waits: one long read a frame. At most MaxPfPending
    // wait (more are not covered); one that no sample follows within PfGiveUpSecs is said so.
    const int MaxPfPending = 4; const double PfGiveUpSecs = 10;
    static readonly long[] _pfStart = new long[MaxPfPending], _pfEnd = new long[MaxPfPending];
    static readonly float[] _pfMs = new float[MaxPfPending];
    static readonly string[] _pfAt = new string[MaxPfPending];
    static int _pfN;
    static void PfKeep(long start, long end, float ms, string at)
    {
        if (_pfN >= MaxPfPending || start <= 0 || AIHardFaults.Off) return;
        _pfStart[_pfN] = start; _pfEnd[_pfN] = end; _pfMs[_pfN] = ms; _pfAt[_pfN] = at; _pfN++;
    }
    public static string TakeHitchFaults()
    {
        if (_pfN == 0) return null;
        string line = null;
        if (AIHardFaults.LastT >= _pfEnd[0])
        {
            line = AIHardFaults.Covering(_pfStart[0], _pfEnd[0], out long n, out long tb, out long ta)
                ? AIHardFaults.CoverLine(_pfAt[0], _pfMs[0], n, _pfStart[0], _pfEnd[0], tb, ta, Stopwatch.Frequency)
                : $"HITCHPF at={_pfAt[0]} frame {_pfMs[0]:F1}ms: proc hard faults not covered (no sample before its start)";
        }
        else if ((Stopwatch.GetTimestamp() - _pfEnd[0]) / (double)Stopwatch.Frequency > PfGiveUpSecs)
            line = $"HITCHPF at={_pfAt[0]} frame {_pfMs[0]:F1}ms: proc hard faults not covered (no sample after its end in {PfGiveUpSecs:F0} s)";
        if (line == null) return null;
        for (int k = 1; k < _pfN; k++) { _pfStart[k - 1] = _pfStart[k]; _pfEnd[k - 1] = _pfEnd[k]; _pfMs[k - 1] = _pfMs[k]; _pfAt[k - 1] = _pfAt[k]; }
        _pfN--;
        return line;
    }

    // the 30 s window for the PERF line; resets it
    public static string WindowNote()
    {
        string s = $"hitches >{HitchMs:F0}ms {_wHitch} (mod at least half {_wModHeavy}, with GC {_wGc}); {_watch.LineAndReset()}";
        _wHitch = 0; _wModHeavy = 0; _wGc = 0;
        return s;
    }
}
