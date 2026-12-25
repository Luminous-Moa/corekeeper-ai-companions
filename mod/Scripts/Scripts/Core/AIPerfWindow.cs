// AIPerfWindow — 모드성능 2차 R0 (design-2.md 3-① P7, 3-② G0): what the next stages are chosen on, counted in 30 s windows.
// Unity-free (core-tests PC2 R0*, path-preparation-tests link it through AIFrameProf).
//   - AIStepBands: the preparation steps (one MoveNext each, AIBrain.StepTimed) by size band — ≤1, 1-2.5, 2.5-5, 5-15, >15 ms —
//     with the phases of the bands above 2.5 ms (count and ms) and the steps' p50 / p95 / max; the tail of the BUDGET line
//     ("… steps=a/b/c/d/e stepP50= stepP95= stepMax= step2.5-5=[phase xN Mms, …] step5-15=[…] step>15=[…]")
//   - AISectionWindow: the frame profiler's sections summed over the window (ms, calls, the frame's largest, bytes allocated
//     inside, inclusive like the ms): the SECTIONS 30 s line — the mod's Σ by section and the sections that allocate most
//   - AIGcWindow: the collections of the window (frames in which a collection count moved: their length and the gaps between
//     them), the bytes allocated (a source the caller names: the main thread's own counter, the frame allocation recorder,
//     or the heap's used size between frame ends) and the used heap: the GCSTAT 30 s line
// Counting only: nothing here decides anything.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AIStepBands
{
    public static readonly double[] Edges = { 1.0, 2.5, 5.0, 15.0 };
    public static readonly string[] Names = { "≤1", "1-2.5", "2.5-5", "5-15", ">15" };
    public const int Bands = 5, FirstNamed = 2, TopPhases = 5;
    private readonly int[] _n = new int[Bands];
    private readonly Dictionary<string, (int n, double ms)>[] _phases = new Dictionary<string, (int, double)>[Bands];
    private readonly List<float> _ms = new List<float>(8192);
    public AIStepBands() { for (int b = 0; b < Bands; b++) _phases[b] = new Dictionary<string, (int, double)>(StringComparer.Ordinal); }
    public static int BandOf(double ms) { int b = 0; while (b < Edges.Length && ms > Edges[b]) b++; return b; }
    public int Count(int band) => _n[band];
    public int Steps => _ms.Count;
    // one preparation step of ms under phase (the phase it started in, "a>b" when it ended in another)
    public void Add(string phase, double ms)
    {
        int b = BandOf(ms);
        _n[b]++;
        if (_ms.Count < 200000) _ms.Add((float)ms);
        if (b < FirstNamed) return;
        var d = _phases[b]; string k = phase ?? "";
        d.TryGetValue(k, out var v); d[k] = (v.n + 1, v.ms + ms);
    }
    // " steps=a/b/c/d/e stepP50=0.31ms stepP95=1.80ms stepMax=41.2ms step2.5-5=[cands:walls x3 9.1ms, …] step5-15=[…] step>15=[…]"
    public string TailAndReset()
    {
        var c = CultureInfo.InvariantCulture;
        _ms.Sort();
        float P(double q) => _ms.Count == 0 ? 0f : _ms[Math.Min(_ms.Count - 1, Math.Max(0, (int)Math.Ceiling(q * _ms.Count) - 1))];
        var sb = new StringBuilder();
        sb.Append(" steps=");
        for (int b = 0; b < Bands; b++) { if (b > 0) sb.Append('/'); sb.Append(_n[b]); }
        sb.Append(" stepP50=").Append(P(0.5).ToString("F2", c)).Append("ms stepP95=").Append(P(0.95).ToString("F2", c)).Append("ms stepMax=").Append(P(1.0).ToString("F1", c)).Append("ms");
        for (int b = FirstNamed; b < Bands; b++)
        {
            var list = new List<KeyValuePair<string, (int n, double ms)>>(_phases[b]);
            list.Sort((x, y) => y.Value.n != x.Value.n ? y.Value.n.CompareTo(x.Value.n) : y.Value.ms != x.Value.ms ? y.Value.ms.CompareTo(x.Value.ms) : string.CompareOrdinal(x.Key, y.Key));
            sb.Append(" step").Append(Names[b]).Append("=[");
            for (int i = 0; i < list.Count && i < TopPhases; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(list[i].Key).Append(" x").Append(list[i].Value.n).Append(' ').Append(list[i].Value.ms.ToString("F1", c)).Append("ms");
            }
            if (list.Count > TopPhases) sb.Append(", +").Append(list.Count - TopPhases);
            sb.Append(']');
        }
        Reset();
        return sb.ToString();
    }
    public void Reset() { Array.Clear(_n, 0, Bands); foreach (var d in _phases) d.Clear(); _ms.Clear(); }
}

public sealed class AISectionWindow
{
    private readonly double[] _ms, _max;
    private readonly int[] _n;
    private readonly long[] _bytes, _self;
    private readonly int[] _an;
    public const int ShownMs = 12, ShownBytes = 8;
    public AISectionWindow(int sections) { _ms = new double[sections]; _max = new double[sections]; _n = new int[sections]; _bytes = new long[sections]; _self = new long[sections]; _an = new int[sections]; }
    public double Ms(int i) => _ms[i];
    public long Bytes(int i) => _bytes[i];
    public int N(int i) => _n[i];
    public double Max(int i) => _max[i];
    // one frame's table (the first count sections): its ms, calls and bytes add up; max keeps the frame's largest
    public void AddFrame(int count, double[] ms, int[] n, long[] bytes, long[] self = null, int[] an = null)
    {
        for (int i = 0; i < count && i < _ms.Length; i++)
        {
            if (n[i] == 0) continue;
            _ms[i] += ms[i]; _n[i] += n[i]; if (ms[i] > _max[i]) _max[i] = ms[i];
            if (bytes != null && bytes[i] > 0) _bytes[i] += bytes[i];
            if (self != null && self[i] > 0) _self[i] += self[i];
            if (an != null) _an[i] += an[i];
        }
    }
    // "ALLOC 30s: mod=61.20MB (the selfs' sum) | self/all: cand.mem.veins 12.40/12.40(n 20), brain 0.30/40.10(n 900), … (heap)"
    // self: outside the nested sections, so the selfs add up without counting a byte twice; every section whose bytes were asked for,
    // n: the calls they were asked for in (a call with a collection in it has no bytes)
    public string AllocLine(double secs, int count, string[] names, string allocSource)
    {
        var c = CultureInfo.InvariantCulture;
        count = Math.Min(count, _self.Length);
        long mod = 0; var by = new List<int>();
        for (int i = 0; i < count; i++) { mod += _self[i]; if (_an[i] > 0) by.Add(i); }
        by.Sort((a, b) => _self[b] != _self[a] ? _self[b].CompareTo(_self[a]) : string.CompareOrdinal(names[a], names[b]));
        var sb = new StringBuilder();
        sb.Append("ALLOC ").Append(secs.ToString("F0", c)).Append("s: mod=").Append((mod / 1048576.0).ToString("F2", c)).Append("MB | self/all: ");
        for (int k = 0; k < by.Count; k++)
        {
            int i = by[k]; if (k > 0) sb.Append(", ");
            sb.Append(names[i]).Append(' ').Append((_self[i] / 1048576.0).ToString("F2", c)).Append('/').Append((_bytes[i] / 1048576.0).ToString("F2", c)).Append("(n ").Append(_an[i]).Append(')');
        }
        if (by.Count == 0) sb.Append('-');
        return sb.Append(" (").Append(allocSource).Append(')').ToString();
    }
    // "SECTIONS 30s: mod=148.2ms (top sections) | ms: brain 120.1(n 900, frame max 41.0), … | alloc: cand.mem.veins 12.40MB, … (heap)"
    public string LineAndReset(double secs, int count, string[] names, bool[] top, string allocSource)
    {
        var c = CultureInfo.InvariantCulture;
        count = Math.Min(count, _ms.Length);
        double mod = 0; for (int i = 0; i < count; i++) if (top != null && top[i]) mod += _ms[i];
        var byMs = new List<int>(); var byB = new List<int>();
        for (int i = 0; i < count; i++) { if (_n[i] > 0) byMs.Add(i); if (_bytes[i] > 0) byB.Add(i); }
        byMs.Sort((a, b) => _ms[b] != _ms[a] ? _ms[b].CompareTo(_ms[a]) : string.CompareOrdinal(names[a], names[b]));
        byB.Sort((a, b) => _bytes[b] != _bytes[a] ? _bytes[b].CompareTo(_bytes[a]) : string.CompareOrdinal(names[a], names[b]));
        var sb = new StringBuilder();
        sb.Append("SECTIONS ").Append(secs.ToString("F0", c)).Append("s: mod=").Append(mod.ToString("F1", c)).Append("ms | ms: ");
        for (int k = 0; k < byMs.Count && k < ShownMs; k++)
        {
            int i = byMs[k]; if (k > 0) sb.Append(", ");
            sb.Append(names[i]).Append(' ').Append(_ms[i].ToString("F1", c)).Append("(n ").Append(_n[i]).Append(", frame max ").Append(_max[i].ToString("F1", c)).Append(')');
        }
        if (byMs.Count == 0) sb.Append('-');
        sb.Append(" | alloc: ");
        if (allocSource == null) sb.Append("off");
        else
        {
            for (int k = 0; k < byB.Count && k < ShownBytes; k++)
            {
                int i = byB[k]; if (k > 0) sb.Append(", ");
                sb.Append(names[i]).Append(' ').Append((_bytes[i] / 1048576.0).ToString("F2", c)).Append("MB");
            }
            if (byB.Count == 0) sb.Append('-');
            sb.Append(" (").Append(allocSource).Append(')');
        }
        Array.Clear(_ms, 0, _ms.Length); Array.Clear(_max, 0, _max.Length); Array.Clear(_n, 0, _n.Length); Array.Clear(_bytes, 0, _bytes.Length); Array.Clear(_self, 0, _self.Length); Array.Clear(_an, 0, _an.Length);
        return sb.ToString();
    }
}

public sealed class AIGcWindow
{
    private readonly List<float> _gcFrame = new List<float>(64), _gap = new List<float>(64);
    private int _n, _frames;
    private double _lastGcAt = double.NaN;
    private long _alloc; private bool _allocKnown;
    // one frame end: its length, the collections it saw (any generation), the bytes allocated in it (< 0: not known)
    public void Frame(double nowSecs, double dtMs, int collections, long allocBytes)
    {
        _frames++;
        if (allocBytes >= 0) { _alloc += allocBytes; _allocKnown = true; }
        if (collections <= 0) return;
        _n += collections;
        _gcFrame.Add((float)dtMs);
        if (!double.IsNaN(_lastGcAt)) _gap.Add((float)(nowSecs - _lastGcAt));
        _lastGcAt = nowSecs;
    }
    public int Collections => _n;
    // "GCSTAT 30s: n=4 frames=4 gcFrameMs=52.1/56.0 gapS=6.2/3.1 allocMB/s=3.80(heap) usedMB=1135"
    // (gcFrameMs: the median / longest frame that saw a collection; gapS: the median / shortest seconds between such frames)
    public string LineAndReset(double secs, string allocSource, long usedBytes)
    {
        var c = CultureInfo.InvariantCulture;
        _gcFrame.Sort(); _gap.Sort();
        float Med(List<float> l) => l.Count == 0 ? 0f : l[(l.Count - 1) / 2];
        var sb = new StringBuilder();
        sb.Append("GCSTAT ").Append(secs.ToString("F0", c)).Append("s: n=").Append(_n).Append(" frames=").Append(_gcFrame.Count)
          .Append(" gcFrameMs=").Append(Med(_gcFrame).ToString("F1", c)).Append('/').Append((_gcFrame.Count == 0 ? 0f : _gcFrame[_gcFrame.Count - 1]).ToString("F1", c))
          .Append(" gapS=").Append(Med(_gap).ToString("F1", c)).Append('/').Append((_gap.Count == 0 ? 0f : _gap[0]).ToString("F1", c))
          .Append(" allocMB/s=").Append(_allocKnown && secs > 0 ? (_alloc / 1048576.0 / secs).ToString("F2", c) : "-").Append('(').Append(allocSource ?? "off").Append(')')
          .Append(" usedMB=").Append(usedBytes >= 0 ? (usedBytes >> 20).ToString(c) : "?");
        _gcFrame.Clear(); _gap.Clear(); _n = 0; _frames = 0; _alloc = 0; _allocKnown = false;
        return sb.ToString();
    }
}

// The bytes a stretch of code allocated, read from a counter the caller picks once (AIFrameProf.AllocSource). The main thread's
// own counter (GC.GetAllocatedBytesForCurrentThread) is exact where the runtime keeps it (Unity's 32-bit Mono does; the 64-bit
// embedded one read 0 — work/…/impl-4.md R0); the heap's used size (GC.GetTotalMemory(false)) moves by whole heap blocks and
// drops at a collection, so a stretch with a collection in it is not counted (Cut).
public static class AIAllocMeter
{
    // the counter to use: "thread" when it moved by about what was allocated, else "heap" when it is cheap, else null (off)
    public static string Pick(long threadMoved, long heapCostNs, long probeBytes)
    {
        if (threadMoved >= probeBytes / 2) return "thread";
        if (heapCostNs >= 0 && heapCostNs <= 500) return "heap";
        return null;
    }
    // Splits scope and frame-fallback allocation sources: heap probes stay on frame-end GCSTAT unless scope heap sampling is opted in.
    public static void ResolveSources(string picked, bool scopeHeapOn, out string scopeSource, out string frameFallbackSource, out string noteLabel)
    {
        if (picked == "thread") { scopeSource = "thread"; frameFallbackSource = "thread"; noteLabel = "thread"; }
        else if (picked == "heap")
        {
            frameFallbackSource = "heap";
            scopeSource = scopeHeapOn ? "heap" : null;
            noteLabel = scopeHeapOn ? "heap" : "frame-heap";
        }
        else { scopeSource = null; frameFallbackSource = null; noteLabel = "off"; }
    }
    // bytes between two readings, or -1 when not countable (a collection between them, or the reading went down)
    public static long Delta(long before, long after, int gcBefore, int gcAfter) => gcAfter != gcBefore || after < before ? -1 : after - before;
}
