// AIBuildProbe — measuring only (2026-11-13 기록쓰기분리 구현 3; report-stall.md 권고 1–3): why a report build
// (AIPlanReport.ReportJson) or a frame takes long when the mod's own work does not explain it.
// - AIBuildLap: the parts of one build timed one after another (Mark at each boundary: no code moves, the report bytes
//   stay the same); each part also goes to the frame profiler (Sink), and Top(n) names the largest for the sent line.
// - AISysProbe: this thread's CPU time (GetThreadTimes) against the wall clock — wall >> cpu means the thread waited
//   (page faults, preemption), close means work or GC; the process's page fault count and working set
//   (GetProcessMemoryInfo). Windows only; anywhere else, or when a call fails once, it answers -1 from then on and never
//   throws.
// - SentExtra: the fields added to "PLANNER: report #N sent … buildMs=x" — no ':' and no '{' in them, so
//   Tools/ai-bridge/replay.mjs (reportChars=\d+[^:{]*: ) reads the line as before.
// - AIWaitProbe (waitdiag 2026-11-14): cycle-exact main-thread CPU, the process's and the machine's CPU and the process's
//   IO over one frame, for the HITCH line (see the class).
// Unity-free (Tools/core-tests RecWriterTests RW14–RW16, WaitProbeTests WP1–WP9).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public sealed class AIBuildLap
{
    private long _t;
    private readonly List<(string name, double ms)> _laps = new List<(string, double)>();
    public Action<string, double> Sink;
    public IReadOnlyList<(string name, double ms)> Laps => _laps;

    public void Start() { _laps.Clear(); _t = Stopwatch.GetTimestamp(); }

    // the time since the last mark (or Start) is this part's
    public void Mark(string name)
    {
        long now = Stopwatch.GetTimestamp();
        double ms = (now - _t) * 1000.0 / Stopwatch.Frequency;
        _t = now;
        _laps.Add((name, ms));
        try { Sink?.Invoke(name, ms); } catch { }
    }

    // "rp.craft 30.1,rp.exp 5.0,rp.obs 3.2": the n largest parts (a part marked twice counts once, summed), largest first
    public string Top(int n)
    {
        var sum = new Dictionary<string, double>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var l in _laps) { if (!sum.ContainsKey(l.name)) { sum[l.name] = 0; order.Add(l.name); } sum[l.name] += l.ms; }
        order.Sort((a, b) => { int c = sum[b].CompareTo(sum[a]); return c != 0 ? c : 0; });
        var sb = new StringBuilder();
        for (int i = 0; i < order.Count && i < n; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(order[i]).Append(' ').Append(sum[order[i]].ToString("F1", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    // " cpuMs=12.3 gc=0/0/0" (cpuMs=? when the thread time cannot be read) and, when the build took topFromMs or more,
    // " top=rp.craft 30.1,rp.exp 5.0,rp.obs 3.2"
    public static string SentExtra(double buildMs, double cpuMs, int gc0, int gc1, int gc2, string top, double topFromMs = 50)
    {
        var inv = CultureInfo.InvariantCulture;
        string s = $" cpuMs={(cpuMs < 0 ? "?" : cpuMs.ToString("F1", inv))} gc={gc0}/{gc1}/{gc2}";
        if (buildMs >= topFromMs && !string.IsNullOrEmpty(top)) s += " top=" + top.Replace(":", "").Replace("{", "").Replace("}", "");
        return s;
    }
}

public static class AISysProbe
{
    private static bool _threadOff, _memOff;
    private static readonly uint PmcSize = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters));

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint cb, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);

    private static bool Windows => Environment.OSVersion.Platform == PlatformID.Win32NT;

    // the calling thread's CPU time (user + kernel) in ms; -1 when it cannot be read
    public static double ThreadCpuMs()
    {
        if (_threadOff) return -1;
        try
        {
            if (!Windows) { _threadOff = true; return -1; }
            if (!GetThreadTimes(GetCurrentThread(), out _, out _, out long k, out long u)) { _threadOff = true; return -1; }
            return (k + u) / 10000.0;   // 100 ns units
        }
        catch { _threadOff = true; return -1; }
    }

    // the process's page fault count so far and its working set in bytes; false when they cannot be read
    public static bool Memory(out long pageFaults, out long workingSet)
    {
        pageFaults = -1; workingSet = -1;
        if (_memOff) return false;
        try
        {
            if (!Windows) { _memOff = true; return false; }
            var c = new ProcessMemoryCounters { cb = PmcSize };
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out c, c.cb)) { _memOff = true; return false; }
            pageFaults = c.PageFaultCount; workingSet = (long)c.WorkingSetSize.ToUInt64();
            return true;
        }
        catch { _memOff = true; return false; }
    }
}

// waitdiag (2026-11-14, wait-frames.md 5절 1·2): what the main thread waited on in a long frame. One snapshot per frame end
// (AIFrameProf.FrameEnd, into a struct field: no string, no allocation); the HITCH line gets the differences over the
// frame only when it is written (Fields).
// - main: the main thread's CPU cycles (QueryThreadCycleTime) in ms. The kernel adds a thread's cycles from the processor's
//   cycle counter at every switch, so the value is exact to well under a microsecond (GetThreadTimes moves in 15.6 ms
//   steps). Cycles become ms with CyclesPerMs, measured once on a background thread (Calibrate: the most cycles per
//   Stopwatch ms over a few short busy windows; being switched out only lowers a window).
// - proc: every thread of the process (QueryProcessCycleTime), the same unit; proc - main = the game's other threads
//   (job workers, render, audio). procTimes: the same from GetProcessTimes (clock-tick sampled, coarse; a cross-check).
// - sys: the whole machine's busy share, % of all logical processors: 100 - the processors' idle cycles
//   (QueryIdleProcessorCycleTime, the same counter) over the frame's wall cycles. GetSystemTimes says the same share (within
//   about 2 points over 0.5 s here) but costs 25-48 us a call and moves in 15.6 ms steps; this costs about 6 us.
// - io: the process's IO operations (read / write / other) and bytes read+written (GetProcessIoCounters).
// Every call is guarded: after a failure that value reads -1 from then on ("?" in the line) and nothing throws.
public struct AIWaitSnap
{
    public long Ts;                          // Stopwatch timestamp
    public long MainCyc, ProcCyc;            // cycles; -1 = not read
    public long ProcTime;                    // 100 ns (kernel + user, all threads); -1
    public long SysIdleCyc;                  // idle cycles summed over the processors; -1
    public int SysCpus;                      // how many processors that sum covers
    public long IoR, IoW, IoO, IoBytes;      // operation counts and read+write bytes; -1
    // goals.check 대기 5.2 (2026-11-15): the whole machine's hard page fault reads (SYSTEM_PERFORMANCE_INFORMATION
    // PageReadIoCount = the "Memory\Page Reads/sec" count) and the pages they read (PageReadCount); 32-bit counters; -1
    public long SysPageReads, SysPagesIn;
}

public sealed class AIWaitProbe
{
    // the calling thread and this process (pseudo handles); the game calls it on the main thread
    public static readonly AIWaitProbe Main = new AIWaitProbe(IntPtr.Zero, IntPtr.Zero, true);
    public static readonly int Cpus = Math.Max(1, Environment.ProcessorCount);

    private readonly IntPtr _thread, _process;
    private readonly bool _current;
    private bool _cycOff, _pcycOff, _ptOff, _sysOff, _ioOff;

    private AIWaitProbe(IntPtr thread, IntPtr process, bool current) { _thread = thread; _process = process; _current = current; }
    // tests: a probe on the given handles (an invalid handle makes the thread / process calls fail)
    public static AIWaitProbe ForHandles(IntPtr thread, IntPtr process) => new AIWaitProbe(thread, process, false);

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryIdleProcessorCycleTime(ref uint bufferLength, [Out] ulong[] buffer);
    private ulong[] _idle = new ulong[Math.Max(1, Environment.ProcessorCount)];
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    private static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;

    // goals.check 대기 5.2 (2026-11-15, K5 t=3097.5: was it a hard page fault? The process's PageFaultCount counts soft faults
    // too): NtQuerySystemInformation(SystemPerformanceInformation) — the machine's counters, one call (a few microseconds).
    // The layout (phnt SYSTEM_PERFORMANCE_INFORMATION): 4 LARGE_INTEGER (IdleProcessTime, IoRead/Write/OtherTransferCount),
    // then ULONGs IoRead/Write/OtherOperationCount 0x20..0x28, AvailablePages 0x2C, CommittedPages 0x30, CommitLimit 0x34,
    // PeakCommitment 0x38, PageFaultCount 0x3C, CopyOnWriteCount 0x40, TransitionCount 0x44, CacheTransitionCount 0x48,
    // DemandZeroCount 0x4C, PageReadCount 0x50, PageReadIoCount 0x54 (core-tests WP10 checks AvailablePages and CommitLimit
    // against GlobalMemoryStatusEx, so the offsets before them hold).
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass, [Out] byte[] info, int length, out int returnLength);
    private const int SystemPerformanceInformation = 2, StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    public const int OffAvailablePages = 0x2C, OffCommitLimit = 0x34, OffPageReadCount = 0x50, OffPageReadIoCount = 0x54;
    private byte[] _perf = new byte[1024];
    private bool _pgOff;

    // the SYSTEM_PERFORMANCE_INFORMATION bytes into buf (grown once when the system's struct is longer); false when not read
    private static bool ReadPerf(ref byte[] buf)
    {
        int st = NtQuerySystemInformation(SystemPerformanceInformation, buf, buf.Length, out int ret);
        if (st == StatusInfoLengthMismatch && ret > buf.Length && ret <= 65536) { buf = new byte[ret]; st = NtQuerySystemInformation(SystemPerformanceInformation, buf, buf.Length, out ret); }
        return st == 0 && (ret == 0 || ret >= OffPageReadIoCount + 4);
    }
    // tests: one read of the machine's counters (-1 each when they cannot be read)
    public static bool SysPerf(out long availablePages, out long commitLimit, out long pagesIn, out long pageReads)
    {
        availablePages = commitLimit = pagesIn = pageReads = -1;
        try
        {
            if (!Windows) return false;
            var b = new byte[1024];
            if (!ReadPerf(ref b)) return false;
            availablePages = BitConverter.ToUInt32(b, OffAvailablePages); commitLimit = BitConverter.ToUInt32(b, OffCommitLimit);
            pagesIn = BitConverter.ToUInt32(b, OffPageReadCount); pageReads = BitConverter.ToUInt32(b, OffPageReadIoCount);
            return true;
        }
        catch { return false; }
    }

    public bool MainOff => _cycOff;
    public bool ProcOff => _pcycOff && _ptOff && _ioOff;

    // Fills s; a value that cannot be read is -1. Never throws.
    public void Take(ref AIWaitSnap s)
    {
        s.Ts = Stopwatch.GetTimestamp();
        s.MainCyc = s.ProcCyc = s.ProcTime = s.SysIdleCyc = s.IoR = s.IoW = s.IoO = s.IoBytes = s.SysPageReads = s.SysPagesIn = -1;
        if (!Windows) { _cycOff = _pcycOff = _ptOff = _sysOff = _ioOff = _pgOff = true; return; }
        IntPtr th = _thread, pr = _process;
        if (!_cycOff) try { if (_current) th = GetCurrentThread(); if (QueryThreadCycleTime(th, out ulong c)) s.MainCyc = (long)c; else _cycOff = true; } catch { _cycOff = true; }
        if (_current && (!_pcycOff || !_ptOff || !_ioOff)) try { pr = GetCurrentProcess(); } catch { _pcycOff = _ptOff = _ioOff = true; }
        if (!_pcycOff) try { if (QueryProcessCycleTime(pr, out ulong c)) s.ProcCyc = (long)c; else _pcycOff = true; } catch { _pcycOff = true; }
        if (!_ptOff) try { if (GetProcessTimes(pr, out _, out _, out long k, out long u)) s.ProcTime = k + u; else _ptOff = true; } catch { _ptOff = true; }
        if (!_sysOff) try { s.SysIdleCyc = IdleCycles(out s.SysCpus); } catch { _sysOff = true; }
        if (!_ioOff) try { if (GetProcessIoCounters(pr, out IoCounters io)) { s.IoR = (long)io.ReadOps; s.IoW = (long)io.WriteOps; s.IoO = (long)io.OtherOps; s.IoBytes = (long)(io.ReadBytes + io.WriteBytes); } else _ioOff = true; } catch { _ioOff = true; }
        if (!_pgOff) try { if (ReadPerf(ref _perf)) { s.SysPagesIn = BitConverter.ToUInt32(_perf, OffPageReadCount); s.SysPageReads = BitConverter.ToUInt32(_perf, OffPageReadIoCount); } else _pgOff = true; } catch { _pgOff = true; }   // goals.check 대기 5.2
    }

    // the processors' idle cycles summed (-1 and off when they cannot be read); the buffer grows once if it is short
    private long IdleCycles(out int cpus)
    {
        cpus = 0;
        uint len = (uint)(_idle.Length * 8);
        if (!QueryIdleProcessorCycleTime(ref len, _idle))
        {
            if (len <= _idle.Length * 8 || len > 8 * 4096) { _sysOff = true; return -1; }
            _idle = new ulong[len / 8];
            len = (uint)(_idle.Length * 8);
            if (!QueryIdleProcessorCycleTime(ref len, _idle)) { _sysOff = true; return -1; }
        }
        int n = Math.Min(_idle.Length, (int)(len / 8));
        ulong sum = 0;
        for (int i = 0; i < n; i++) sum += _idle[i];
        cpus = n;
        return n > 0 ? (long)sum : -1;
    }

    // ------------------------------------------------------------------ cycles per ms
    private static long _cpmBits = BitConverter.DoubleToInt64Bits(-1);
    private static int _calStarted;
    // the cycle counter's rate (cycles per ms); -1 until measured (or when it cannot be)
    public static double CyclesPerMs => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _cpmBits));
    public static void SetCyclesPerMs(double v) => Interlocked.Exchange(ref _cpmBits, BitConverter.DoubleToInt64Bits(v));

    // Busy windows on the calling thread: the most thread cycles per Stopwatch ms (-1 when the counter cannot be read).
    public static double Calibrate(int windows = 8, double windowMs = 4)
    {
        try
        {
            if (!Windows) return -1;
            IntPtr th = GetCurrentThread();
            double best = -1;
            for (int w = 0; w < windows; w++)
            {
                if (!QueryThreadCycleTime(th, out ulong c0)) return -1;
                long t0 = Stopwatch.GetTimestamp(), t1;
                long until = t0 + (long)(windowMs * Stopwatch.Frequency / 1000.0);
                do t1 = Stopwatch.GetTimestamp(); while (t1 < until);
                if (!QueryThreadCycleTime(th, out ulong c1)) return -1;
                double ms = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                if (ms > 0 && c1 >= c0) best = Math.Max(best, (c1 - c0) / ms);
            }
            return best;
        }
        catch { return -1; }
    }

    // once: Calibrate on a background thread (about 32 ms of one core, below normal priority: being switched out only lowers a
    // window, and the largest window is kept), then CyclesPerMs is set
    public static void StartCalibration()
    {
        if (Interlocked.Exchange(ref _calStarted, 1) != 0) return;
        try { new Thread(() => { try { SetCyclesPerMs(Calibrate()); } catch { } }) { IsBackground = true, Name = "AIWaitProbeCal", Priority = ThreadPriority.BelowNormal }.Start(); }
        catch { }
    }

    // ------------------------------------------------------------------ the HITCH line's part
    // "; probe main=3.21ms proc=45.2ms procTimes=46.9ms sys=12.0% cpus=16 ioR=3 ioW=5 ioO=40 ioKB=120 rate=4.700GHz at=01:09:12.345"
    // (a value that cannot be read: "?"; "" when nothing at all can be read). No " | " in it: it stands before " | sections".
    public static string Fields(in AIWaitSnap a, in AIWaitSnap b, double cyclesPerMs, string at)
    {
        var inv = CultureInfo.InvariantCulture;
        bool any = a.MainCyc >= 0 || a.ProcCyc >= 0 || a.ProcTime >= 0 || a.SysIdleCyc >= 0 || a.IoR >= 0;
        if (!any) return "";
        bool cyc = cyclesPerMs > 0;
        string Cyc(long x, long y, string f) => cyc && x >= 0 && y >= x ? ((y - x) / cyclesPerMs).ToString(f, inv) + "ms" : "?";
        string D(long x, long y) => x >= 0 && y >= x ? (y - x).ToString(inv) : "?";
        int cpus = b.SysCpus > 0 ? b.SysCpus : Cpus;
        string sys = "?";
        double wallCyc = (b.Ts - a.Ts) * cyclesPerMs * 1000.0 / Stopwatch.Frequency * cpus;
        if (cyc && a.SysIdleCyc >= 0 && b.SysIdleCyc >= a.SysIdleCyc && a.SysCpus == b.SysCpus && wallCyc > 0)
            sys = (Math.Max(0, Math.Min(100, 100 - (b.SysIdleCyc - a.SysIdleCyc) * 100.0 / wallCyc))).ToString("F1", inv) + "%";
        string pt = a.ProcTime >= 0 && b.ProcTime >= a.ProcTime ? ((b.ProcTime - a.ProcTime) / 10000.0).ToString("F1", inv) + "ms" : "?";
        string kb = a.IoBytes >= 0 && b.IoBytes >= a.IoBytes ? ((b.IoBytes - a.IoBytes) / 1024).ToString(inv) : "?";
        return "; probe main=" + Cyc(a.MainCyc, b.MainCyc, "F2") + " proc=" + Cyc(a.ProcCyc, b.ProcCyc, "F1") + " procTimes=" + pt
            + " sys=" + sys + " cpus=" + cpus.ToString(inv)
            + " ioR=" + D(a.IoR, b.IoR) + " ioW=" + D(a.IoW, b.IoW) + " ioO=" + D(a.IoO, b.IoO) + " ioKB=" + kb
            + " rate=" + (cyc ? (cyclesPerMs / 1e6).ToString("F3", inv) + "GHz" : "?")
            + (string.IsNullOrEmpty(at) ? "" : " at=" + at);
    }

    // goals.check 대기 5.2: "; sys hard-fault reads +12 pages +340" — the whole machine's hard page fault reads over the frame
    // and the pages they brought in ("" when not read). After the probe fields and before " | sections" (waitclass.mjs
    // probeOf ends its match at the ';'). A frame whose main thread had little CPU (probe main=) while these jumped waited on
    // paging somewhere on the machine — this process's own share is not separable here (its page faults +N count soft ones).
    public static string PagingFields(in AIWaitSnap a, in AIWaitSnap b)
    {
        if (a.SysPageReads < 0 || b.SysPageReads < 0) return "";
        var inv = CultureInfo.InvariantCulture;
        uint reads = (uint)(b.SysPageReads - a.SysPageReads);   // 32-bit counters: a wrap is a small difference
        string pages = a.SysPagesIn >= 0 && b.SysPagesIn >= 0 ? ((uint)(b.SysPagesIn - a.SysPagesIn)).ToString(inv) : "?";
        return "; sys hard-fault reads +" + reads.ToString(inv) + " pages +" + pages;
    }
}

// goals.check 대기 5.2 검수 M2 최소안 (downlog-review.md, 2026-11-15): this process's own hard page faults. The machine-wide
// count (PagingFields) also counts other processes' mapped-file and cache reads, so on a disk full of someone else's work it
// rises in any long frame. Here, once a second on a thread-pool timer (never on the main thread, no watchdog): one
// NtQuerySystemInformation(SystemProcessInformation) — the whole process list, a few ms of that pool thread — and this
// process's SYSTEM_PROCESS_INFORMATION.HardFaultCount: every thread of the process (job workers, render, audio, Unity's
// async reads too), not the main thread's own.
// - Field (the HITCH line): the last 1 s window, "; proc hard faults +N in 1.0s, 0.4s old". It ENDED that many seconds before
//   the line, so it overlaps the frame by max(0, min(window, frame - age)) only — with age >= frame it is the second BEFORE
//   the frame and says nothing of it (재검수 R-M1).
// - Covering (the HITCHPF line, 재검수 R-M1): the window from the last sample before the frame's start to the first one after
//   its end — it covers the frame (and up to about a second on each side). AIFrameProf keeps the frame's two timestamps and
//   asks once that sample is there (one long read per frame while a HITCH waits, nothing otherwise).
// The main thread only reads a few numbers under a lock when such a line is written.
// x64 layout (phnt): NextEntryOffset 0x00 (ULONG), NumberOfThreads 0x04, WorkingSetPrivateSize 0x08, HardFaultCount 0x10
// (ULONG), NumberOfThreadsHighWatermark 0x14, CycleTime 0x18 (ULONGLONG), …, ImageName 0x38 (UNICODE_STRING, 16),
// BasePriority 0x48, UniqueProcessId 0x50 (HANDLE). Not 64-bit: off. core-tests WP11a checks this process's entry: found by
// its id, its thread count and high watermark, its cycle time between two QueryProcessCycleTime reads (so 0x04..0x18 hold).
public static class AIHardFaults
{
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass, [Out] byte[] info, int length, out int returnLength);
    private const int SystemProcessInformation = 5, StatusInfoLengthMismatch = unchecked((int)0xC0000004), MaxBuffer = 32 << 20;
    public const int OffNext = 0x00, OffThreads = 0x04, OffHardFaults = 0x10, OffThreadsHigh = 0x14, OffCycleTime = 0x18, OffPid = 0x50;
    public const int PeriodMs = 1000;
    private const int Ring = 16;   // 16 s of samples: a frame's covering window is found in it

    public struct Entry { public long HardFaults, CycleTime; public int Threads, ThreadsHigh; }

    private static readonly object _gate = new object();
    private static Timer _timer;
    private static int _started;
    private static bool _off;
    private static byte[] _buf = new byte[1 << 19];
    private static long _pid = -1;
    // the samples (Stopwatch time, hard fault count) in ring order from _head; _count of them
    private static readonly long[] _ts = new long[Ring], _ns = new long[Ring];
    private static int _head, _count;
    private static long _lastT = -1;   // the newest sample's time (Interlocked: the main thread's per-frame look while a HITCH waits)

    public static bool Off { get { lock (_gate) return _off; } }
    /// <summary>The newest sample's Stopwatch time (-1: none yet). No lock, no allocation.</summary>
    public static long LastT => Interlocked.Read(ref _lastT);

    /// <summary>Once: the 1 s timer on the thread pool (the first sample at once there).</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8) { lock (_gate) _off = true; return; }
            _timer = new Timer(_ => Tick(), null, 0, Timeout.Infinite);
        }
        catch { lock (_gate) _off = true; }
    }

    private static void Tick()
    {
        try
        {
            if (Sample(out long n))
            {
                long t = Stopwatch.GetTimestamp();
                lock (_gate) Push(t, n);
                Interlocked.Exchange(ref _lastT, t);
            }
            else { lock (_gate) _off = true; return; }
        }
        catch { lock (_gate) _off = true; return; }
        try { _timer?.Change(PeriodMs, Timeout.Infinite); } catch { }   // one shot each: a slow sample never overlaps the next
    }

    private static void Push(long t, long n)
    {
        int i;
        if (_count < Ring) { i = (_head + _count) % Ring; _count++; }
        else { i = _head; _head = (_head + 1) % Ring; }   // full: the oldest gives its place
        _ts[i] = t; _ns[i] = n;
    }

    // tests: the ring filled by hand, as the timer fills it
    public static void ResetForTests() { lock (_gate) { _head = 0; _count = 0; _off = false; } Interlocked.Exchange(ref _lastT, -1); }
    public static void PushForTests(long t, long n) { lock (_gate) Push(t, n); Interlocked.Exchange(ref _lastT, t); }

    /// <summary>This process's hard fault count now (one SystemProcessInformation call); false when it cannot be read.</summary>
    public static bool Sample(out long hardFaults) { bool ok = Sample(out Entry e); hardFaults = ok ? e.HardFaults : -1; return ok; }
    public static bool Sample(out Entry e)
    {
        e = new Entry { HardFaults = -1, CycleTime = -1, Threads = -1, ThreadsHigh = -1 };
        if (IntPtr.Size != 8 || Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
        if (_pid < 0) _pid = Process.GetCurrentProcess().Id;
        byte[] b = _buf;
        int st = NtQuerySystemInformation(SystemProcessInformation, b, b.Length, out int ret);
        for (int k = 0; k < 4 && st == StatusInfoLengthMismatch; k++)
        {
            int want = Math.Max(b.Length * 2, ret + (1 << 18));
            if (want > MaxBuffer) return false;
            b = _buf = new byte[want];
            st = NtQuerySystemInformation(SystemProcessInformation, b, b.Length, out ret);
        }
        if (st != 0) return false;
        int at = 0, end = Math.Min(b.Length, ret > 0 ? ret : b.Length);
        while (at + OffPid + 8 <= end)
        {
            long pid = BitConverter.ToInt64(b, at + OffPid);
            if (pid == _pid)
            {
                e.HardFaults = BitConverter.ToUInt32(b, at + OffHardFaults); e.Threads = (int)BitConverter.ToUInt32(b, at + OffThreads);
                e.ThreadsHigh = (int)BitConverter.ToUInt32(b, at + OffThreadsHigh); e.CycleTime = (long)BitConverter.ToUInt64(b, at + OffCycleTime);
                return true;
            }
            uint next = BitConverter.ToUInt32(b, at + OffNext);
            if (next == 0) break;
            at += (int)next;
        }
        return false;
    }

    /// <summary>"; proc hard faults +N in 1.0s, 0.4s old" from the last two samples ("" before two samples or when off).</summary>
    public static string Field()
    {
        long t0 = -1, n0 = -1, t1 = -1, n1 = -1;
        lock (_gate)
        {
            if (_off) return "";
            if (_count >= 2) { int i1 = (_head + _count - 1) % Ring, i0 = (_head + _count - 2) % Ring; t0 = _ts[i0]; n0 = _ns[i0]; t1 = _ts[i1]; n1 = _ns[i1]; }
        }
        return FieldOf(t0, n0, t1, n1, Stopwatch.GetTimestamp(), Stopwatch.Frequency);
    }
    public static string FieldOf(long t0, long n0, long t1, long n1, long now, long freq)
    {
        if (t0 < 0 || t1 <= t0 || n0 < 0 || n1 < 0) return "";
        var inv = CultureInfo.InvariantCulture;
        uint d = (uint)(n1 - n0);   // a 32-bit counter
        double win = (t1 - t0) / (double)freq, age = Math.Max(0, (now - t1) / (double)freq);
        return "; proc hard faults +" + d.ToString(inv) + " in " + win.ToString("F1", inv) + "s, " + age.ToString("F1", inv) + "s old";
    }

    /// <summary>
    /// 재검수 R-M1: the window covering [start, end] — the last sample at or before start and the first at or after end.
    /// False while there is no sample after end yet, or when no sample before start is in the ring (never was, or left it).
    /// </summary>
    public static bool Covering(long start, long end, out long faults, out long tBefore, out long tAfter)
    {
        faults = -1; tBefore = tAfter = -1;
        lock (_gate)
        {
            int ia = -1, ib = -1;
            for (int k = 0; k < _count; k++)
            {
                int i = (_head + k) % Ring;
                if (_ts[i] <= start) ia = i;
                if (_ts[i] >= end && ib < 0) ib = i;
            }
            if (ia < 0 || ib < 0) return false;
            faults = (uint)(_ns[ib] - _ns[ia]); tBefore = _ts[ia]; tAfter = _ts[ib];
            return true;
        }
    }

    /// <summary>
    /// "HITCHPF at=01:09:12.345 frame 526.8ms: proc hard faults +N over 1.9s covering it (0.6s before its start, 0.8s after
    /// its end)" — at = the HITCH line's at= (hitch.mjs joins the two by it).
    /// </summary>
    public static string CoverLine(string at, float frameMs, long faults, long start, long end, long tBefore, long tAfter, long freq)
    {
        var inv = CultureInfo.InvariantCulture;
        string Sec(long a, long b) => ((b - a) / (double)freq).ToString("F1", inv);
        return "HITCHPF at=" + (string.IsNullOrEmpty(at) ? "?" : at) + " frame " + frameMs.ToString("F1", inv) + "ms: proc hard faults +" + faults.ToString(inv)
            + " over " + Sec(tBefore, tAfter) + "s covering it (" + Sec(tBefore, start) + "s before its start, " + Sec(end, tAfter) + "s after its end)";
    }
}
