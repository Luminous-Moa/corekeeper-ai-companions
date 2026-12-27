// AINoProgress — the common watch for "the same choice again and again while nothing changes" (2026-11-11 반복오류,
// work note 2026-11-11-반복오류-진단.md: live run 07:19, 26 minutes of which about 14 without progress — an exploration
// going back and forth inside the closed base, dig:0,0 chosen 343 times with "벽 0개" each, dirt walls mined for 6.8
// minutes under a "store" step, a corridor restart chosen 16-18 times in 6 s). Unity-free (core-tests NP).
//
// Each script choice is noted here (kind, key, where the character stood) with the facts that count
// as progress: the goal revision, the bag, the cells seen so far, the running action's work. Progress empties the window; a
// fight holds it (no answer counted, no verdict) and the first facts after it are compared with those before it. A verdict is
// "stalled" when, in the last WindowSeconds (at least MinDecisions answers when they came slower), the character stayed
// inside a BoxTiles box and one choice shape (the key with its numbers taken out) was picked SameCount times, or two
// shapes took turns. The watch only orders and marks choices; it never removes a choice.
//
// The numbers (근거: Tools/noprogress-scan on scenes-0719; core-tests NP replays the same decisions):
//  - WindowSeconds 20 / MinDecisions 12: the dirt-wall loop answered every ~3.3 s (9 answers in 20 s), dig:0,0 every 0.4 s.
//  - SameCount 8, AltEach 3, MaxShapes 3: the two corridor restarts were 16 and 18 answers long (caught at 1187 s and
//    625 s); the exploration loop is two or three shapes in turn (exit choice / continue of a run started from an area
//    / continue of a restarted run: 6-7, 5-6 and 3-5 of 12-16).
//  - BoxTiles 12: the closed-base wander spanned up to 10.7 tiles in a window; a walk along a known way leaves 12 tiles
//    in about 3 s (walk speed ~4 tiles/s).
//  - not caught with these: wood gathering 127-210 s and copper gathering 1189-1238 s (the bag grows), the smelt wait
//    898-952 s (waits are not counted).
using System;
using System.Collections.Generic;
using System.Text;

public sealed class NoProgressFacts
{
    public int goalRev;
    public GoalKind goalKind;
    public string goalItem = "";               // "" none
    public IDictionary<string, int> bag;       // item id -> count (null: not read, no bag judgment this time)
    public int seenCells = -1;                 // cells seen so far (a count that only grows; -1: not read)
    public bool inCombat;
    // 검수 1 고칠 것 4: the running action's own confirmed work (ILifeResult.ConfirmedWork: tiles tilled / watered / planted,
    // items cooked, crafted, moved …) and its run number; -1: the running action has no such count
    public int run = -1, runWork = -1;
    public float at = float.NaN;               // when these facts were read (realtimeSinceStartup; NaN: not known)
    public bool followOffScreen;               // true when GoalKind.Follow is approaching an off-screen known target (not near)
}

public sealed class NoProgressVerdict
{
    public bool Stalled;
    public float Seconds;                      // from the first to the last answer of the judged window
    public int Decisions;
    // the repeated shape(s) with their counts, most picked first: one shape, or up to MaxShapes taking turns
    public readonly List<KeyValuePair<string, int>> Shapes = new List<KeyValuePair<string, int>>();
    public float MinX, MaxX, MinY, MaxY;
    public int CountOf(string kind, string key)
    {
        if (!Stalled) return 0;
        string s = AINoProgress.Shape(kind, key);
        foreach (var kv in Shapes) if (kv.Key == s) return kv.Value;
        return 0;
    }
    public bool Repeats(string kind, string key) => CountOf(kind, key) > 0;
    // the repeated choices are exploration moves (corridor / exit choices), whatever the goal
    public bool TravelLike { get { if (!Stalled) return false; foreach (var kv in Shapes) if (!AINoProgress.TravelShape(kv.Key)) return false; return true; } }
    public string ShapesKey { get { var l = new List<string>(); foreach (var kv in Shapes) l.Add(kv.Key); l.Sort(StringComparer.Ordinal); return string.Join(" / ", l); } }
}

public static class AINoProgress
{
    public const float WindowSeconds = 20f;
    public const int MinDecisions = 12;
    public const int SameCount = 8;
    public const int AltEach = 3;
    public const int MaxShapes = 3;            // choices taking turns: at most this many shapes, each picked AltEach times or more
    public const float BoxTiles = 12f;
    public const float SharePercent = 80f;     // the repeated shape(s) are at least this share of the window
    public const float StaleSeconds = 30f;     // no answer for this long: the window says nothing about now
    public const int MaxEntries = 96;

    // The shape of a choice: its key with every number taken out and a list of targets cut after the first one
    // ("gather:mine:-1,-4|mine:-2,-3|…" and a 30-target group are one shape; "travel:restart:431:13,-15" and
    // "travel:restart:432:13,-15" too). "continue" of a run has the run's key, so starting and continuing one action are
    // one shape. A choice without a key is its kind.
    public static string Shape(string kind, string key)
    {
        string k = key ?? "";
        if (k == "") return kind ?? "";
        int bar = k.IndexOf('|');
        bool cut = bar >= 0;
        if (cut) k = k.Substring(0, bar);
        var sb = new StringBuilder(k.Length + 2);
        bool inNum = false;
        for (int i = 0; i < k.Length; i++)
        {
            char c = k[i];
            bool digit = c >= '0' && c <= '9';
            bool minus = c == '-' && i + 1 < k.Length && k[i + 1] >= '0' && k[i + 1] <= '9' && !inNum;
            if (digit || minus) { if (!inNum) sb.Append('#'); inNum = true; }
            else { sb.Append(c); inNum = false; }
        }
        if (cut) sb.Append("|…");
        return sb.Length > 60 ? sb.ToString(0, 60) : sb.ToString();
    }
    public static bool TravelShape(string shape) => (shape ?? "").StartsWith("travel:", StringComparison.Ordinal);

    // Choices that are not counted as a shape: standing by choice (wait, smeltwait, cookwait, farmwait: a wait for a station / crop is not
    // a loop).
    // 검수 1 작은 것: the "continue" of a running wait (kind continue, key smeltwait:… / cookwait:… / wait) is a wait too.
    public static bool Counted(string kind, string key = "")
    {
        string k = kind ?? "";
        if (k == "" || k.IndexOf("wait", StringComparison.Ordinal) >= 0) return false;
        return !(k == "continue" && WaitKey(key));
    }
    static bool WaitKey(string key)
    {
        string head = key ?? ""; int colon = head.IndexOf(':'); if (colon >= 0) head = head.Substring(0, colon);
        return head.IndexOf("wait", StringComparison.Ordinal) >= 0;
    }

    // Goals the watch judges: real goals, and follow while approaching an off-screen known target.
    public static bool Watched(GoalKind kind, bool followOffScreen = false)
        => kind != GoalKind.None && kind != GoalKind.Free && (kind != GoalKind.Follow || followOffScreen);

    // Exploration / movement goals: a stalled window brings the "dig out" choice to the front (사용자 결정 2026-11-11:
    // "같은 공간을 배회하면 벽을 부수는 선택지를 우선순위로 뜨게").
    public static bool MoveGoal(GoalKind kind, bool destApproach = false) => destApproach || kind == GoalKind.Explore || kind == GoalKind.Goto || kind == GoalKind.Home || kind == GoalKind.Grave || kind == GoalKind.Hunt;

    // Goals that are done by moving things out of the bag: a gain is not their progress (the dirt-wall loop under
    // "기지 상자에 WallDirtBlock 보관": the bag went 41 -> 110+ and nothing was stored).
    public static bool PutAway(GoalKind kind) => kind == GoalKind.Store || kind == GoalKind.Drop || kind == GoalKind.Give;
    // Goals whose step takes the goal's item out of the bag (stored, placed, put into a station, planted).
    static bool LossCounts(GoalKind kind) => PutAway(kind) || kind == GoalKind.Place || kind == GoalKind.Smelt || kind == GoalKind.Cook || kind == GoalKind.Farm;

    // What in the bag change counts as progress ("" none): a gain (not for put-away goals), or under a goal that moves
    // its item out a loss of that item (any item when the goal names none; not right after eating).
    public static string BagProgress(IDictionary<string, int> before, IDictionary<string, int> after, GoalKind kind, string goalItem, string lastKind)
    {
        if (before == null || after == null) return "";
        bool gains = !PutAway(kind), losses = LossCounts(kind);
        foreach (var kv in after)
        {
            before.TryGetValue(kv.Key, out int b);
            if (gains && kv.Value > b) return $"가방 {kv.Key} +{kv.Value - b}";
        }
        if (!losses) return "";
        foreach (var kv in before)
        {
            after.TryGetValue(kv.Key, out int a);
            if (a >= kv.Value) continue;
            if (!string.IsNullOrEmpty(goalItem)) { if (kv.Key == goalItem) return $"가방 {kv.Key} -{kv.Value - a}"; }
            else if (lastKind != "eat") return $"가방 {kv.Key} -{kv.Value - a}";
        }
        return "";
    }

    public const int DigOutChoices = 2;        // the "dig out" ways offered at once (each needs a route plan)
    public const int DigOutPlanTries = 4;      // 검수 1 작은 것: route plans spent on them per build (ends without a way included)
    // 검수 1 고칠 것 2: the direct "dig out" choices are offered only while the watch says the character wanders — under an
    // exploration / movement goal, or with exploration moves repeated under any goal. ("No walk shows anything new" alone
    // is the ordinary state in this game — every wall beside a seen floor is seen too: 1006 of the 1015 scenes of the live
    // run — so it is only a fact said on the choice, never the reason to offer it.)
    public static bool DigOutWanted(NoProgressVerdict v, GoalKind goal, bool destApproach = false) => v != null && v.Stalled && (MoveGoal(goal, destApproach) || v.TravelLike);

    // The end of a choice build as one rule (the brain passes its candidates): the repeated choices and the dig-out choices
    // brought forward are counted, then ordered. Returns (repeated, dig-out in front). Nothing is removed.
    public static (int marked, int dug) Surface<T>(List<T> list, NoProgressVerdict v, bool digOutFront, Func<T, string> kind, Func<T, string> key,
        Func<T, bool> isDigOut, Func<T, bool> staysAhead, Func<T, bool> keepsPlace = null)
    {
        if (v == null || !v.Stalled) return (0, 0);
        int marked = 0, dug = 0;
        foreach (var c in list)
        {
            if (digOutFront && isDigOut(c)) dug++;
            else if (v.Repeats(kind(c), key(c))) marked++;
        }
        // keepsPlace (공식 284c1700 위로 올리며): a repeated choice another rule gave its place — the goal chest's direct errand,
        // put first after the combat choices (AIFieldChoices.LeadAfterCombat; its repeated failures are AICandidateAssembler's
        // FailNote rule) — is marked but not sent to the end
        Order(list, c => !(digOutFront && isDigOut(c)) && v.Repeats(kind(c), key(c)) && !(keepsPlace != null && keepsPlace(c)), c => digOutFront && isDigOut(c), staysAhead);
        return (marked, dug);
    }

    // Order only: the "dig out" choices right after the leading combat choices, the repeated choices at the end; the
    // rest keeps its order. Nothing is removed.
    public static void Order<T>(List<T> list, Func<T, bool> repeated, Func<T, bool> digOut, Func<T, bool> staysAhead)
    {
        var front = list.FindAll(c => digOut(c));
        var back = list.FindAll(c => !digOut(c) && repeated(c));
        if (front.Count == 0 && back.Count == 0) return;
        list.RemoveAll(c => digOut(c) || repeated(c));
        int at = 0;
        while (at < list.Count && staysAhead(list[at])) at++;
        list.InsertRange(at, front);
        list.AddRange(back);
    }

    static string N(float v) => ((int)Math.Round(v)).ToString();
    public static string BoxText(NoProgressVerdict v) => $"x {N(v.MinX)}~{N(v.MaxX)}, y {N(v.MinY)}~{N(v.MaxY)}";

    // On a repeated choice: "방금 N번 골랐고 변화 없음".
    public static string ChoiceFact(NoProgressVerdict v, string kind, string key)
    {
        if (v == null || !v.Stalled) return "";
        int n = v.CountOf(kind, key);
        if (n == 0) return "";
        return $" [되풀이: 이 꼴의 선택을 최근 {N(v.Seconds)}초·결정 {v.Decisions}개 가운데 {n}번 골랐고, 그동안 위치는 {BoxText(v)} 안, 가방·목표 진척·새로 본 칸 변화 없음]";
    }
    // On the "dig out" choice brought to the front.
    public static string DigOutFact(NoProgressVerdict v)
        => v == null || !v.Stalled ? "" : $" [같은 곳을 맴도는 중: 최근 {N(v.Seconds)}초·결정 {v.Decisions}개 동안 위치 {BoxText(v)} 안, 새로 본 칸 없음 — 벽을 파서 나가는 길]";
}

// Holds walk keys that ended immediately at Start without moving while standing near the same spot or inside the target arrival radius for HoldSeconds.
public sealed class InstantDoneMemory
{
    public const float MoveTiles = 0.3f, HoldSeconds = 30f;
    public const int MaxEntries = 32;
    struct Entry { public string key; public float x, y, at, tx, ty, arrive; public int count; }
    readonly List<Entry> _entries = new List<Entry>();
    public string Logged = "";                 // the fact last written to the log / the upper LLM's events (once per change)
    public int Count { get; private set; }     // times in a row the same walk ended at once on the same spot
    static bool WithinRadius(float x, float y, float tx, float ty, float r)
    {
        float dx = x - tx, dy = y - ty;
        return dx * dx + dy * dy <= r * r;
    }
    static bool StillAtInstantSpot(Entry e, float x, float y)
        => (Math.Abs(x - e.x) <= MoveTiles && Math.Abs(y - e.y) <= MoveTiles)
           || (e.arrive > 0f && WithinRadius(x, y, e.tx, e.ty, e.arrive));
    public void Note(string key, float x, float y, float now, float targetX = 0f, float targetY = 0f, float arriveTiles = 0f)
    {
        string k = key ?? "";
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].key != k) continue;
            var e = _entries[i];
            bool again = StillAtInstantSpot(e, x, y);
            e.count = again ? e.count + 1 : 1;
            e.x = x; e.y = y; e.at = now; e.tx = targetX; e.ty = targetY; e.arrive = arriveTiles;
            _entries[i] = e;
            Count = e.count;
            return;
        }
        if (_entries.Count >= MaxEntries)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
                if (now - _entries[i].at >= HoldSeconds) _entries.RemoveAt(i);
            if (_entries.Count >= MaxEntries) _entries.RemoveAt(0);
        }
        _entries.Add(new Entry { key = k, x = x, y = y, at = now, tx = targetX, ty = targetY, arrive = arriveTiles, count = 1 });
        Count = 1;
    }
    public bool Held(string key, float x, float y, float now)
    {
        if (string.IsNullOrEmpty(key)) return false;
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.key == key && now - e.at < HoldSeconds && StillAtInstantSpot(e, x, y))
                return true;
        }
        return false;
    }
    // The build's step as one rule: the walks held now are taken out of the list and returned (C: the only place the repeat
    // fixes remove a choice — a walk that just proved to do nothing from this spot).
    public List<T> Hold<T>(List<T> list, Func<T, bool> isWalk, Func<T, string> key, float x, float y, float now)
    {
        var held = list.FindAll(c => isWalk(c) && Held(key(c), x, y, now));
        if (held.Count > 0) list.RemoveAll(c => held.Contains(c));
        return held;
    }
    public static string Fact(string key, float dist)
        => $"'{key}' 걷기는 방금 여기서 고르자마자 '도착'으로 끝남(움직임 0, 목표까지 {dist:F1}칸) — 이 자리에 서 있는 동안은 다시 내지 않음";
}

public sealed class NoProgressWatch
{
    struct Entry { public double t, x, y; public string shape; }   // doubles of the float values (the scan tool computes the same way)
    readonly List<Entry> _win = new List<Entry>();
    bool _has; int _goalRev, _seen = -1; Dictionary<string, int> _bag; string _lastKind = ""; int _run = -1, _runWork = -1;
    public string LastReset = "";              // why the window was last emptied (log / tests)
    public int Count => _win.Count;

    public void Reset(string why) { _win.Clear(); LastReset = why ?? ""; }

    // a fight holds the window (from the first facts read in it, _heldAt): no answer is counted, no verdict is given, and the facts
    // before it stay what the first facts after it are compared with — a goal changed, cells seen, the bag or the run's work grown
    // during it empty the window then as ever; nothing changed: the window goes on, its answers put later by the fight's length
    bool _held; float _heldAt = float.NaN;
    public bool Held => _held;

    // The progress facts against the last ones seen; empties the window when something that counts changed.
    public void Observe(NoProgressFacts f)
    {
        if (f == null) return;
        string why = "";
        if (!AINoProgress.Watched(f.goalKind, f.followOffScreen)) why = "감시하지 않는 목표";
        else if (f.inCombat)
        {
            if (!_held) { _held = true; _heldAt = f.at; }
            return;
        }
        else if (_has)
        {
            if (f.goalRev != _goalRev) why = "목표 바뀜";
            else if (f.seenCells >= 0 && _seen >= 0 && f.seenCells > _seen) why = $"새로 본 칸 +{f.seenCells - _seen}";
            else why = AINoProgress.BagProgress(_bag, f.bag, f.goalKind, f.goalItem, _lastKind);
            // 검수 1 고칠 것 4: the same run confirmed more of its own work (a field tilled or watered tile by tile changes
            // neither the bag nor the seen cells)
            if (why == "" && f.run >= 0 && f.run == _run && f.runWork > _runWork && _runWork >= 0) why = $"하던 일의 확인된 작업 +{f.runWork - _runWork}";
        }
        bool wasHeld = _held; float heldAt = _heldAt;
        _held = false; _heldAt = float.NaN;
        _has = true; _goalRev = f.goalRev; _run = f.run; _runWork = f.runWork;
        if (f.seenCells >= 0) _seen = f.seenCells;
        if (f.bag != null) _bag = new Dictionary<string, int>(f.bag, StringComparer.Ordinal);
        if (why != "") Reset(why);
        else if (wasHeld && !float.IsNaN(heldAt) && !float.IsNaN(f.at) && f.at > heldAt)
        {
            double away = f.at - heldAt;
            for (int i = 0; i < _win.Count; i++) { var e = _win[i]; e.t += away; _win[i] = e; }
        }
    }

    // One script choice before it is applied or rechecked.
    public void Note(float t, float x, float y, string kind, string key, NoProgressFacts f)
    {
        Observe(f);
        bool watched = f == null || AINoProgress.Watched(f.goalKind, f.followOffScreen) && !f.inCombat;
        if (watched && AINoProgress.Counted(kind, key))
        {
            _win.Add(new Entry { t = t, x = x, y = y, shape = AINoProgress.Shape(kind, key) });
            if (_win.Count > AINoProgress.MaxEntries) _win.RemoveRange(0, _win.Count - AINoProgress.MaxEntries);
        }
        _lastKind = kind ?? "";
    }

    // f: the facts now (null: only what the answers showed). now: for the stale rule. While a fight holds the window: not stalled
    public NoProgressVerdict Verdict(float now, NoProgressFacts f = null)
    {
        Observe(f);
        var v = new NoProgressVerdict();
        if (_held) return v;
        int n = _win.Count;
        if (n < AINoProgress.SameCount) return v;
        var last = _win[n - 1];
        if (now - last.t > AINoProgress.StaleSeconds) return v;
        if (n < AINoProgress.MinDecisions && last.t - _win[0].t < AINoProgress.WindowSeconds) return v;
        int from = n - 1;
        while (from > 0 && last.t - _win[from - 1].t <= AINoProgress.WindowSeconds) from--;
        if (n - from < AINoProgress.MinDecisions) from = Math.Max(0, n - AINoProgress.MinDecisions);
        int m = n - from;
        if (m < AINoProgress.SameCount) return v;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = from; i < n; i++)
        {
            var e = _win[i];
            counts[e.shape] = counts.TryGetValue(e.shape, out int c) ? c + 1 : 1;
            if (e.x < minX) minX = e.x; if (e.x > maxX) maxX = e.x; if (e.y < minY) minY = e.y; if (e.y > maxY) maxY = e.y;
        }
        var top = new List<KeyValuePair<string, int>>(counts);
        top.Sort((a, b) => a.Value != b.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
        v.Seconds = (float)(last.t - _win[from].t); v.Decisions = m;
        v.MinX = (float)minX; v.MaxX = (float)maxX; v.MinY = (float)minY; v.MaxY = (float)maxY;
        if (Math.Max(maxX - minX, maxY - minY) > AINoProgress.BoxTiles) return v;
        // one shape SameCount times, or the fewest top shapes (at most MaxShapes, each AltEach times or more) that together
        // are SameCount picks; either way SharePercent of the window
        int take = 0, sum = 0;
        if (top[0].Value >= AINoProgress.SameCount && top[0].Value * 100f >= AINoProgress.SharePercent * m) take = 1;
        else
            for (int i = 0; i < top.Count && i < AINoProgress.MaxShapes && top[i].Value >= AINoProgress.AltEach; i++)
            {
                sum += top[i].Value;
                if (i >= 1 && sum >= AINoProgress.SameCount && sum * 100f >= AINoProgress.SharePercent * m) { take = i + 1; break; }
            }
        if (take == 0) return v;
        v.Stalled = true;
        for (int i = 0; i < take; i++) v.Shapes.Add(top[i]);
        return v;
    }
}
