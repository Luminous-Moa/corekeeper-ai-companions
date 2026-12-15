// AIPrepBudget — the frame budget of the mod's heavy work tied to the screen's frame period (모드성능 설계 2026-11-23, 3-① / 6절
// S0·S1). Unity-free (core-tests PF*, path-preparation-tests).
//   - AIFramePeriod: the frame period T = the median of the last 120 frame times (Time.unscaledDeltaTime; a window behind
//     others, held at 30 fps, gives that value).
//   - Prep(T) = clamp(0.15·T, 0.8, 3.0) ms: the preparations' share of one frame (120 Hz 1.25, 60 Hz 2.5, 30 fps 3.0).
//     Path(T) = clamp(0.10·T, 0.5, 2.0) ms: the shared path worker's share (S3/S5 use it; S1 only reports it).
//     Unknown T (no frame yet) gives the old fixed 3.0 ms.
//   - AIBudgetWindow: the 30 s window of the BUDGET line (S0): the period, the budgets in force, missed frame periods (a frame
//     of k periods missed k-1 vsyncs), the preparations' use per frame (p50 / p95 / max, frames over the budget) and the
//     scheduler's waits (budget waits, combat-first waits, starved turns).
//   - AISiteTally: sync searches by call site (PLAN-SYNC 30 s line, PREP-MISS per build): count, total and longest ms.
//   - AIPrepQueue (S1): who of the live preparations may step this frame and how much (AIBrain.StepPreparation asks it).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AIFramePeriod
{
    public const int Frames = 120;
    private readonly float[] _ring = new float[Frames];
    private readonly float[] _sorted = new float[Frames];
    private int _n, _next;
    private bool _dirty;
    private float _median;
    // one frame time (ms); a non-frame (0, negative, over a second: a load or a pause) is not counted
    public void Add(float dtMs)
    {
        if (!(dtMs > 0f) || dtMs > 1000f) return;
        _ring[_next] = dtMs; _next = (_next + 1) % Frames; if (_n < Frames) _n++;
        _dirty = true;
    }
    public int Count => _n;
    // the median of the kept frame times; 0 when none
    public float MedianMs
    {
        get
        {
            if (_n == 0) return 0f;
            if (!_dirty) return _median;
            Array.Copy(_ring, _sorted, _n);
            Array.Sort(_sorted, 0, _n);
            _median = (_n & 1) == 1 ? _sorted[_n / 2] : 0.5f * (_sorted[_n / 2 - 1] + _sorted[_n / 2]);
            _dirty = false;
            return _median;
        }
    }
    public void Clear() { _n = 0; _next = 0; _dirty = false; _median = 0f; }
}

public static class AIPrepBudget
{
    public const double PrepShare = 0.15, PrepMinMs = 0.8, PrepMaxMs = 3.0;
    public const double PathShare = 0.10, PathMinMs = 0.5, PathMaxMs = 2.0;
    public const double FixedMs = 3.0;   // before S1 (and with no frame period yet): the old fixed preparation budget
    // 굶김 막기 (3-①, 4-4): a preparation that got no turn for this many frames gets half the budget on its next frame
    public const int StarveFrames = 30;
    public static double Prep(double periodMs) => periodMs > 0 ? Clamp(PrepShare * periodMs, PrepMinMs, PrepMaxMs) : FixedMs;
    public static double Path(double periodMs) => periodMs > 0 ? Clamp(PathShare * periodMs, PathMinMs, PathMaxMs) : PathMaxMs;
    // 전투 준비 (4-2 6, Q5 decided by HEAD): a combat preparation stands first and may use twice the budget (only it goes over 3 ms)
    public static double Combat(double prepMs) => 2 * prepMs;
    // the vsyncs a frame of dtMs missed at period T (a frame of 2 periods missed 1); 0 when T is unknown
    public static int Missed(double dtMs, double periodMs) => periodMs > 0 ? Math.Max(0, (int)Math.Round(dtMs / periodMs) - 1) : 0;
    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
}

// The 30 s window of the BUDGET line. The scheduler adds its slices and waits; the frame end (AIPerf.Frame) closes each frame.
public sealed class AIBudgetWindow
{
    private readonly List<float> _prep = new List<float>(4096);   // the preparations' ms of each frame that ran one
    private double _frameUsed, _frameCap;
    private bool _frameRan;
    private int _frames, _missed, _late, _over, _over1, _waits, _combatFirst, _starved, _combatFrames;
    private double _periodSum; private int _periodN;
    private double _prepBudget, _pathBudget;
    // one preparation slice of this frame (ms) under the cap (ms) it ran with
    public void Slice(double ms, double capMs, bool combat)
    {
        _frameUsed += ms; _frameRan = true;
        if (capMs > _frameCap) _frameCap = capMs;
        if (combat) _combatFrame = true;
    }
    private bool _combatFrame;
    public void Wait(bool combatFirst) { _waits++; if (combatFirst) _combatFirst++; }
    public void Starved() { _starved++; }
    // the frame end: its time and the period / budgets in force
    public void EndFrame(double dtMs, double periodMs, double prepBudgetMs, double pathBudgetMs)
    {
        _frames++;
        int m = AIPrepBudget.Missed(dtMs, periodMs);
        _missed += m; if (m > 0) _late++;
        if (periodMs > 0) { _periodSum += periodMs; _periodN++; }
        _prepBudget = prepBudgetMs; _pathBudget = pathBudgetMs;
        if (_frameRan)
        {
            _prep.Add((float)_frameUsed);
            if (_frameUsed > _frameCap) { _over++; if (_frameUsed > _frameCap + 1.0) _over1++; }
            if (_combatFrame) _combatFrames++;
        }
        _frameUsed = 0; _frameCap = 0; _frameRan = false; _combatFrame = false;
        Pace(dtMs);
    }

    // 모드성능2 R0 (사용자: 끊김은 평균 fps가 아니라 프레임 시간이 순간적으로 튀는 것): the frame pacing of the window — the frame
    // times' p50 / p95 / p99, the jump over the frame before (dt − previous dt, only a rise counts) p99 and how many rose by more than
    // 8 / 16 ms, and the frames longer than fixed caps (60 fps 16.7, 45 fps 22.2, 30 fps 33.3 ms). Plain ms, so 120 Hz, 60 Hz and a
    // capped frame rate count alike (a 60 Hz run's 16.7 ms frames sit at the 60 fps cap: over16.7 counts only what is longer than it,
    // with a 0.5 ms slack for the vsync's jitter). A non-frame (0, negative, over a second) is left out and breaks the jump chain.
    public static readonly double[] PaceCaps = { 16.7, 22.2, 33.3 };
    public const double PaceSlackMs = 0.5;
    private readonly List<float> _dt = new List<float>(16384), _jump = new List<float>(16384);
    private readonly int[] _overCap = new int[3];
    private int _jump8, _jump16;
    private double _prevDt = -1;
    private void Pace(double dtMs)
    {
        if (!(dtMs > 0) || dtMs > 1000) { _prevDt = -1; return; }
        if (_dt.Count < 200000) _dt.Add((float)dtMs);
        for (int i = 0; i < PaceCaps.Length; i++) if (dtMs > PaceCaps[i] + PaceSlackMs) _overCap[i]++;
        if (_prevDt > 0)
        {
            double j = Math.Max(0, dtMs - _prevDt);
            if (_jump.Count < 200000) _jump.Add((float)j);
            if (j > 8) _jump8++; if (j > 16) _jump16++;
        }
        _prevDt = dtMs;
    }
    // " frameP50=8.33ms frameP95=9.10ms frameP99=16.70ms jumpP99=8.20ms jump8=12 jump16=3 over16.7=20 over22.2=8 over33.3=2" and a fresh window
    // (the previous frame is kept: the first jump of the next window is against the last frame of this one)
    public string PacingTailAndReset()
    {
        var c = CultureInfo.InvariantCulture;
        _dt.Sort(); _jump.Sort();
        float P(List<float> l, double q) => l.Count == 0 ? 0f : l[Math.Min(l.Count - 1, Math.Max(0, (int)Math.Ceiling(q * l.Count) - 1))];
        var sb = new StringBuilder();
        sb.Append(" frameP50=").Append(P(_dt, 0.5).ToString("F2", c)).Append("ms frameP95=").Append(P(_dt, 0.95).ToString("F2", c)).Append("ms frameP99=").Append(P(_dt, 0.99).ToString("F2", c))
          .Append("ms jumpP99=").Append(P(_jump, 0.99).ToString("F2", c)).Append("ms jump8=").Append(_jump8).Append(" jump16=").Append(_jump16);
        for (int i = 0; i < PaceCaps.Length; i++) sb.Append(" over").Append(PaceCaps[i].ToString("0.0", c)).Append('=').Append(_overCap[i]);
        _dt.Clear(); _jump.Clear(); Array.Clear(_overCap, 0, _overCap.Length); _jump8 = 0; _jump16 = 0;
        return sb.ToString();
    }
    public int Frames => _frames;
    // "BUDGET 30s: period=8.33ms prep=1.25ms path=0.83ms frames=3600 missed=40 late=35 prepFrames=1200 prepP50=1.10ms
    // prepP95=1.40ms prepMax=9.80ms over=30 over1=5 waits=400 combatFirst=12 starved=0 combatFrames=0" and a fresh window
    public string LineAndReset(double secs)
    {
        var c = CultureInfo.InvariantCulture;
        _prep.Sort();
        float P(double q) => _prep.Count == 0 ? 0f : _prep[Math.Min(_prep.Count - 1, Math.Max(0, (int)Math.Ceiling(q * _prep.Count) - 1))];
        var sb = new StringBuilder();
        sb.Append("BUDGET ").Append(secs.ToString("F0", c)).Append("s: period=").Append((_periodN > 0 ? _periodSum / _periodN : 0).ToString("F2", c)).Append("ms")
          .Append(" prep=").Append(_prepBudget.ToString("F2", c)).Append("ms path=").Append(_pathBudget.ToString("F2", c)).Append("ms")
          .Append(" frames=").Append(_frames).Append(" missed=").Append(_missed).Append(" late=").Append(_late)
          .Append(" prepFrames=").Append(_prep.Count).Append(" prepP50=").Append(P(0.5).ToString("F2", c)).Append("ms prepP95=").Append(P(0.95).ToString("F2", c))
          .Append("ms prepMax=").Append(P(1.0).ToString("F2", c)).Append("ms over=").Append(_over).Append(" over1=").Append(_over1)
          .Append(" waits=").Append(_waits).Append(" combatFirst=").Append(_combatFirst).Append(" starved=").Append(_starved).Append(" combatFrames=").Append(_combatFrames);
        _prep.Clear(); _frames = 0; _missed = 0; _late = 0; _over = 0; _over1 = 0; _waits = 0; _combatFirst = 0; _starved = 0; _combatFrames = 0;
        _periodSum = 0; _periodN = 0;
        return sb.ToString();
    }
}

// Sync searches by call site: "n=3 ms=24.1 max=12.0 sites=AIBrain.Candidates.cs:286 x2 14.0ms max 12.0, AICombat.cs:1592 x1 10.1ms max 10.1"
public sealed class AISiteTally
{
    private sealed class Site { public int N; public double Ms, Max; }
    private readonly Dictionary<string, Site> _sites = new Dictionary<string, Site>(StringComparer.Ordinal);
    public int N { get; private set; }
    public double Ms { get; private set; }
    public double Max { get; private set; }
    public const int MaxSites = 64, ShownSites = 8;
    public void Add(string site, double ms)
    {
        if (string.IsNullOrEmpty(site)) site = "?";
        if (!_sites.TryGetValue(site, out var s))
        {
            if (_sites.Count >= MaxSites) site = "other";
            if (!_sites.TryGetValue(site, out s)) _sites[site] = s = new Site();
        }
        s.N++; s.Ms += ms; if (ms > s.Max) s.Max = ms;
        N++; Ms += ms; if (ms > Max) Max = ms;
    }
    // "dir/File.cs" line → "File.cs:line"
    public static string SiteOf(string file, int line)
    {
        if (string.IsNullOrEmpty(file)) return "?:" + line.ToString(CultureInfo.InvariantCulture);
        int i = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        return (i >= 0 ? file.Substring(i + 1) : file) + ":" + line.ToString(CultureInfo.InvariantCulture);
    }
    public string Line()
    {
        var c = CultureInfo.InvariantCulture;
        var list = new List<KeyValuePair<string, Site>>(_sites);
        list.Sort((a, b) => b.Value.Ms != a.Value.Ms ? b.Value.Ms.CompareTo(a.Value.Ms) : string.CompareOrdinal(a.Key, b.Key));
        var sb = new StringBuilder();
        sb.Append("n=").Append(N).Append(" ms=").Append(Ms.ToString("F1", c)).Append(" max=").Append(Max.ToString("F1", c)).Append(" sites=");
        for (int i = 0; i < list.Count && i < ShownSites; i++)
        {
            if (i > 0) sb.Append(", ");
            var s = list[i].Value;
            sb.Append(list[i].Key).Append(" x").Append(s.N).Append(' ').Append(s.Ms.ToString("F1", c)).Append("ms max ").Append(s.Max.ToString("F1", c));
        }
        if (list.Count > ShownSites) sb.Append(", +").Append(list.Count - ShownSites).Append(" more");
        return sb.ToString();
    }
    public void Clear() { _sites.Clear(); N = 0; Ms = 0; Max = 0; }
}

// 모드성능 S1 (설계 3-①, 4-2 6, Q5): the preparations' turns in one frame. Each live preparation has an entry; the scheduler
// asks Allow before stepping it and says Used after. The rules:
//   - a combat preparation (the decision built in a fight) stands first: it has its own pool of Combat(budget) = 2·budget
//     a frame, shared by the combat preparations alive; while one is alive the other preparations wait (CombatFirst)
//   - within each pool (combat, the others) one slice is at most the pool / the number of its preparations; the one denied
//     by the used-up pool in the last frame has the first turn of this frame (Turn), so a fixed tick order cannot starve
//     the later ones (검수 1 M2: the combat pool too — two members in a fight take turns)
//   - 굶김 막기: a preparation denied StarveFrames frames in a row is starving until a normal turn comes (검수 1 M3: a starve slice
//     does not reset the count; was one half-budget slice per 30 frames, so a field member's decision behind a long fight took
//     10 s and more). 재검수 1b N2 (HEAD decision): the starving ones share ONE slice of half the budget (B/2) a frame, in turn
//     (the one served longest ago first), so a frame's work stays within 2B + B/2 however many starve
//   - an entry whose owner did not ask in the last frame (stopped, gone) holds no turn and no combat priority
// One step cannot be cut: a slice ends at the first step that reaches its allowance (frames over the budget: BUDGET over=).
public sealed class AIPrepQueue
{
    public sealed class Entry
    {
        public readonly bool Combat;
        public int LastAsk, Waited;
        public bool Disposed;
        internal bool StarveTurn;   // this frame's slice is a starve-guard slice (Used keeps Waited)
        internal readonly int Id; internal int LastStarved = int.MinValue;   // 재검수 1b N2: the turn among the starving (served longest ago first)
        internal Entry(bool combat, int frame, int id) { Combat = combat; LastAsk = frame; Id = id; }
    }
    public enum Why { Run, Budget, Turn, CombatFirst, Starved }
    private readonly List<Entry> _live = new List<Entry>();
    private int _frame = int.MinValue;
    private double _usedNormal, _usedCombat;
    private Entry _first, _firstCombat;
    public int Live => _live.Count;
    // 모드성능 S3 (설계 4-2 3): the path worker's combat lane took ms of this frame's preparation share (it runs before the members'
    // ticks): the normal pool is that much smaller this frame ("그 프레임에 준비는 쉰다"). The combat preparations' own pool is not
    // touched, and a starve slice keeps half of the whole budget (the starve guard stands under a long fight too, 4-4).
    private int _borrowFrame = int.MinValue; private double _borrowMs;
    public void Borrow(int frame, double ms) { _borrowFrame = frame; _borrowMs = Math.Max(0, ms); }
    public double BorrowedAt(int frame) => frame == _borrowFrame ? _borrowMs : 0;
    private int _ids;
    public Entry Add(bool combat, int frame) { var e = new Entry(combat, frame, ++_ids); _live.Add(e); return e; }
    public void Remove(Entry e)
    {
        if (e == null || e.Disposed) return;
        e.Disposed = true; _live.Remove(e);
        if (_first == e) _first = null;
        if (_firstCombat == e) _firstCombat = null;
    }
    private bool Alive(Entry x, int frame) => !x.Disposed && frame - x.LastAsk <= 1;
    // May e step now? frameLeft: what the frame still gives it; sliceCap: one turn's most. false: it waits (why).
    public bool Allow(Entry e, int frame, double budget, out double frameLeft, out double sliceCap, out Why why)
    {
        if (frame != _frame) { _frame = frame; _usedNormal = 0; _usedCombat = 0; }
        e.LastAsk = frame; e.StarveTurn = false;
        frameLeft = 0; sliceCap = 0;
        double pool = e.Combat ? AIPrepBudget.Combat(budget) : budget;
        if (!e.Combat)
            foreach (var x in _live) if (x != e && x.Combat && Alive(x, frame)) { why = Why.CombatFirst; return Starve(e, frame, budget, ref frameLeft, ref sliceCap, ref why); }
        ref Entry first = ref (e.Combat ? ref _firstCombat : ref _first);
        double used = e.Combat ? _usedCombat : _usedNormal;
        double avail = e.Combat ? pool : Math.Max(0, pool - BorrowedAt(frame));
        if (first != null && !Alive(first, frame)) first = null;
        if (first != null && first != e) { why = Why.Turn; return Starve(e, frame, budget, ref frameLeft, ref sliceCap, ref why); }
        if (used >= avail) { if (first == null) first = e; why = Why.Budget; return Starve(e, frame, budget, ref frameLeft, ref sliceCap, ref why); }
        first = null;
        int n = 0; foreach (var x in _live) if (x.Combat == e.Combat && !x.Disposed) n++;
        frameLeft = avail - used; sliceCap = avail / Math.Max(1, n);
        why = Why.Run; return true;
    }
    // denied (why): after StarveFrames denials in a row it is starving. 재검수 1b N2 (HEAD decision): ONE starve slice a frame for all the
    // starving preparations, combat or not — half the budget (B/2) — given in turn, the one served longest ago first (then the older
    // entry), so a frame's preparation work stays within 2B (the combat pool) + B/2 however many wait. A starving one whose turn it is
    // not waits on (Waited kept) — its turn comes as the others are served. (Was: each starving one half its pool every frame.)
    private int _starveFrame = int.MinValue; private bool _starveTaken;
    private bool Starve(Entry e, int frame, double budget, ref double frameLeft, ref double sliceCap, ref Why why)
    {
        if (e.Waited < AIPrepBudget.StarveFrames) { e.Waited++; return false; }
        if (frame != _starveFrame) { _starveFrame = frame; _starveTaken = false; }
        if (_starveTaken) return false;
        foreach (var x in _live)
            if (x != e && x.Waited >= AIPrepBudget.StarveFrames && Alive(x, frame) && !(x.LastAsk == frame && !x.StarveTurn)
                && (x.LastStarved < e.LastStarved || x.LastStarved == e.LastStarved && x.Id < e.Id)) return false;   // not its turn
        _starveTaken = true; e.LastStarved = frame;
        frameLeft = sliceCap = budget / 2; e.StarveTurn = true;
        why = Why.Starved; return true;
    }
    public bool StarveTakenAt(int frame) => frame == _starveFrame && _starveTaken;
    public void Used(Entry e, int frame, double ms)
    {
        if (frame != _frame) { _frame = frame; _usedNormal = 0; _usedCombat = 0; }
        if (e.Combat) _usedCombat += ms; else _usedNormal += ms;
        if (!e.StarveTurn) e.Waited = 0;
    }
    public double UsedNormal => _usedNormal;
    public double UsedCombat => _usedCombat;
}
