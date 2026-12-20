using System;
using System.Collections.Generic;

// Topology from observed geometry. Scripts select the next branch.
public static class AITravelRules
{
    // 가방상자 실기4 결함 1 (placefull (-32,29), E5 3판: '멈춘 곳에서 … 통로로 다시 출발' chosen 49 / 15 times, each run halted at once
    // with '갈래에서 멈춤(0칸)'): a corridor run that starts on the fork's own cell (it came from `entry` = where it stands, heading
    // through `first`) read the fork before it moved. It first steps into the chosen first cell; the fork is said from there.
    public const string ForkHalt = WalkHaltWords.ForkOutcome;   // TravelSkill's halt outcome at a fork (the exit record's words)
    public static int ProgressBucket(int observedCount) => observedCount / 16;
    // Checks whether key was already in map when (capturedGen, capturedSeq) was recorded; tiles absent from firstSeenSeq belong to initial load (seq 0).
    public static bool WasKnownAt(int capturedGen, int currentGen, int capturedSeq,
        Dictionary<Cell, bool> map, Dictionary<Cell, int> firstSeenSeq, Cell key)
    {
        if (capturedGen != currentGen || map == null || !map.ContainsKey(key)) return false;
        return firstSeenSeq == null || !firstSeenSeq.TryGetValue(key, out int first) || first <= capturedSeq;
    }
    public static bool StepInBeforeFork(bool hereIsEntry, bool hereIsFirst) => hereIsEntry && !hereIsFirst;
    // 가방상자 실기5 고칠 것 1 (noway t1020-1109: '북쪽 통로로 출발' from the one-cell corridor (-46,6) into the one-cell junction
    // (-46,7) halted 79 times with 0 cells): a run started on a corridor cell whose chosen first cell is an area cell (a
    // junction too) walks into that cell — the entry into the area then asks its exits. The old test also asked "not yet out
    // of an area", which the first tick on a corridor cell always made false; then the first cell was taken for a relabelled
    // corridor (set to the start cell) and the fork read from the start. One try: when the walk ends and the cell is the same
    // (tried && !walking), the old path goes on.
    public static bool StepIntoArea(bool firstIsArea, bool hereIsCorridor, bool hereIsEntry, bool leftArea, bool tried, bool walking)
        => firstIsArea && hereIsCorridor && hereIsEntry && (!leftArea || !tried || walking);
    // 반복오류 2026-11-11 (D, 실기 07:19 t1183-1189: '멈춘 곳에서 동쪽 통로로 다시 출발 … N번 감, 마지막: 막다른 길(통로 끝
    // 또는 막힘)(0칸)' chosen 16 times in 6 s, each a new run under a new key travel:restart:<run>:13,-15 that halted at once):
    // the same holds for every halt the run makes standing where it started — a dead end, a loop, the seen edge, a cell
    // the analysis does not hold. Outcomes that are not such a halt (led to an area, the walk failed, another choice was
    // made before a result) keep the restart.
    public const string DeadEndHalt = WalkHaltWords.DeadEndOutcome, LoopHalt = WalkHaltWords.LoopOutcome, DarkHalt = WalkHaltWords.DarkOutcome, LostHalt = WalkHaltWords.LostOutcome;
    // 막힘 말 나누기 (사용자 결정 2026-11-15): the chosen exit not found again after the map was analysed anew while crossing
    // (AITravel TickCross: Resolve finds no exit holding or near its gate) — the analysis, not a wall or a collision. The reason
    // carries RelostMark; the halt is MoveHalt.Relost (TickCross tells it)
    public const string RelostHalt = WalkHaltWords.RelostOutcome, RelostMark = "다시 찾지 못함";
    public const string RelostReason = "건너는 동안 공간 분석이 바뀌어 고른 출구를 " + RelostMark + "(벽·막힘을 확인한 것은 아님). 다른 출구는 실행 쪽(이동 규칙·채집 스크립트, 그 밖의 목표면 판단기)이 다시 고름.";
    // Two areas in contact (8판 B3 t=976.5-978.1, 9판 gd2 t=551.6-553.9: the walk flipped between two areas several times a
    // second with no answer from the gather script in between). Entering one asks its exits and walks in toward its centre;
    // that walk can step on a cell of the area just left near their border, which counted as a new visit — asked again,
    // walked toward the other centre, stepped back. A step back into the area just left, while walking in or standing for
    // the answer (not crossing or following: those mean to go there), within BounceSeconds of leaving and at most
    // BounceCells from the last cell walked in it, is not a new visit; the walk in goes on. Later or deeper it is one.
    // Not this: 9판 B3 118↔290 / 118↔104 were crossings the gather script answered each time (R6c-갈래유지 … TURN), not
    // unanswered steps (travelpp-review-1.md).
    public const float BounceSeconds = 2f;
    public const int BounceCells = 2;
    public static bool BounceBack(bool walkingIn, int enteredId, int leftId, float sinceLeft, int cellsFromLeave)
        => walkingIn && enteredId != 0 && enteredId == leftId && sinceLeft >= 0f && sinceLeft < BounceSeconds && cellsFromLeave <= BounceCells;
    // 이동탐험 검수 4 (넘겨받은 결함 2의 원인 나; fix13 L8 2878~2881 'TRAVEL-ENTER repeat 441<->441'): a run that follows a
    // corridor out of a room and steps back on a cell of that same room — the corridor runs along it — within BounceSeconds
    // of first leaving and at most BounceCells from the last cell walked in it has not come in anew. The caller asks this
    // only while the move rules decide (AITravel.cs Tick, behind AIBrain.MoveScriptInCharge).
    public static bool FollowReentry(bool following, int enteredId, int visitId, float sinceLeft, int cellsFromVisit)
        => following && BounceBack(true, enteredId, visitId, sinceLeft, cellsFromVisit);
    // 이동탐험 실기 1 D1 (B1 ex2-a 514.6~516.3: rooms 447 ↔ 467 at (-26,64) / (-27,64), a new question every 0.3 s): crossing a
    // room to an exit that does not lead into the room stepped on (exitLeadsIn false), a step on that room's cell within
    // BounceSeconds of the last tick in the room crossed and at most BounceCells from the last cell walked in it is the walk
    // cutting a corner of the room beside (two rooms side by side, no wall between) — not a new visit. Later or deeper it is
    // one. The caller asks this only while the move rules decide (AITravel.cs Tick, behind AIBrain.MoveScriptInCharge).
    public static bool CrossDip(bool crossing, bool exitLeadsIn, float sinceInVisit, int cellsFromVisit)
        => crossing && !exitLeadsIn && sinceInVisit >= 0f && sinceInVisit < BounceSeconds && cellsFromVisit <= BounceCells;
    // The diagnostic lines for area entries (TRAVEL-ENTER). Counted only on a tick where the body has newly stepped into
    // an area (the area under it changed since the last tick), never per tick standing there. A new visit says one full
    // line when the pair of areas changes; new visits between the same two areas within RepeatSeconds are counted and said
    // once (when the pair changes, every RepeatSay, or at the end). A bounce (BounceBack) is said in full the first time in
    // a visit; later bounces in the visit are counted and said with the next new visit or at the end.
    public sealed class EntryDiagState
    {
        public enum Say { None, Entry, Bounce }
        public const float RepeatSeconds = 10f; public const int RepeatSay = 10;
        private int lastUnder = int.MinValue, a, b, count, visitBounces, bounceVisit; private bool bounceSaid; private float first, last = -1f;
        // every tick: the area under the body (0 none), the visit before this tick, whether this tick is a new visit / a bounce
        public Say Tick(int under, int visit, bool newVisit, bool bounce, float now, out string summary)
        {
            summary = null;
            if (under == lastUnder && !newVisit) return Say.None;   // not a new step into an area (a new visit on the same area — after a bounce, later or deeper — still counts)
            lastUnder = under;
            if (bounce)
            {
                if (!bounceSaid || bounceVisit != visit) { bounceSaid = true; bounceVisit = visit; visitBounces = 1; return Say.Bounce; }
                visitBounces++; return Say.None;
            }
            if (!newVisit) return Say.None;
            var parts = new List<string>(); var vb = BounceSummary(); if (vb != null) parts.Add(vb);
            Say say = Say.Entry; int lo = Math.Min(visit, under), hi = Math.Max(visit, under);
            if (last >= 0f && lo == a && hi == b && now - last < RepeatSeconds)
            {
                count++; last = now; say = Say.None;
                if (count >= RepeatSay) { parts.Add(Repeat()); count = 0; first = now; }
            }
            else { var r = RepeatFlush(); if (r != null) parts.Add(r); a = lo; b = hi; count = 0; first = last = now; }
            summary = parts.Count == 0 ? null : string.Join("; ", parts);
            return say;
        }
        public string Flush()
        {
            var parts = new List<string>(); var vb = BounceSummary(); if (vb != null) parts.Add(vb); var r = RepeatFlush(); if (r != null) parts.Add(r);
            return parts.Count == 0 ? null : string.Join("; ", parts);
        }
        private string BounceSummary()
        {
            string s = bounceSaid && visitBounces > 1 ? $"bounce ignored x{visitBounces} in the visit of {bounceVisit}" : null;
            bounceSaid = false; visitBounces = 0; return s;
        }
        private string RepeatFlush() { if (count <= 0) return null; var s = Repeat(); count = 0; return s; }
        private string Repeat() => $"repeat {a}<->{b} x{count} new visits in {last - first:F1}s";
    }
    // 분석 시간 요약 (이동탐험 실기 2026-11-13): the times of the area analyses (AITravel.Areas) of one character, said as
    // one line at the first analysis SaySeconds or more after the last line: the count, mean and longest of that stretch, and the
    // totals since the first one ("model=off" stays in the line's form: Tools/move-metrics.mjs reads it).
    //   "ANALYSIS 30s: n=12 avg=3.41ms max=9.80ms model=off | total n=240 avg=3.20ms max=14.10ms"
    public sealed class AnalysisTimes
    {
        public const float SaySeconds = 30f;
        private int n, total; private double sum, totalSum; private float max, totalMax, since = -1f;
        public int Total => total;
        public string Note(float ms, float now)
        {
            if (since < 0f) since = now;
            n++; total++; sum += ms; totalSum += ms; if (ms > max) max = ms; if (ms > totalMax) totalMax = ms;
            if (now - since < SaySeconds) return null;
            string line = $"ANALYSIS {now - since:F0}s: n={n} avg={sum / n:F2}ms max={max:F2}ms model=off | total n={total} avg={totalSum / total:F2}ms max={totalMax:F2}ms";
            n = 0; sum = 0; max = 0f; since = now;
            return line;
        }
    }
    // the area ids along a walk, runs merged: "197>118>197"
    public static string AreaRuns(IEnumerable<int> ids, int max = 8)
    {
        var parts = new List<string>(); int prev = int.MinValue;
        foreach (var id in ids) { if (id == prev) continue; prev = id; parts.Add(id == 0 ? "-" : id.ToString()); if (parts.Count >= max) { parts.Add("…"); break; } }
        return string.Join(">", parts);
    }

    // 반복오류 2026-11-11 (A, 실기 07:19 t210-334 / 366-568: an explore goal inside the base, closed by walls on every side —
    // exit choices and 'continue' in turn between the room's own parts, '공간 2' visited 67 times, until the host broke a
    // wall): "closed" = on foot, over the cells this character has observed walkable, no cell is reached that touches a cell
    // never observed. Then no walk shows anything new and the way out is through a wall. state: 1 walkable, 0 blocked,
    // -1 never observed. More than maxCells reached = too large to call closed.
    public const int ClosedMaxCells = 3000;
    public static bool ClosedByWalk(Cell start, Func<Cell, int> state, int maxCells, out int reached)
    {
        var seen = new HashSet<Cell>();
        var stats = AIWayRules.Reach(
            start,
            (c, dx, dy) => new Cell(c.X + dx, c.Y + dy),
            n =>
            {
                int st = state(n);
                if (st < 0) return WayReachStep.Exit;
                return st == 1 ? WayReachStep.Pass : WayReachStep.Block;
            },
            seen,
            dist: null,
            maxDequeue: maxCells,
            stopOnExit: true,
            stopOnEdge: false);
        reached = stats.HitEdge ? stats.Dequeued + 1 : stats.Dequeued;
        if (stats.HitExit || stats.HitEdge) return false;
        if (seen.Count > 1 && state(start) < 0) return false;
        return true;
    }
    // 검수 1 고칠 것 2: this is true for most of a played cave, not only for a walled-in base (a seen floor's walls are
    // seen with it): 1006 of the 1015 scenes of the live run, inside the base (118-132 cells) and after leaving it (445-797).
    // So it is a fact said on the dig-out choice while the no-progress watch offers it, not a reason to offer it.
    public static string ClosedText(int cells) => $"걸어서는 새로 볼 곳이 없음(걸어서 닿는 아는 칸 {cells}칸이 모두 이미 본 벽·물건에 둘러싸임)";

    // Builds the gather-goal exploration summary line from the final offered candidate counts.
    public static string GatherExploreFact(
        bool wantExplore, bool travelRunning,
        int exploreOptions, bool canMine, bool hasWalkExplore)
    {
        if (!wantExplore) return "탐험은 따지지 않음(보이는 곳에 목표 일이 있었음)";
        if (travelRunning && exploreOptions == 0) return "탐험 이동 진행 중";
        if (exploreOptions > 0) return $"탐험 후보 {exploreOptions}개";
        if (!canMine && !hasWalkExplore) return "걸어서 갈 새 땅 없음(파서 가는 탐험은 곡괭이·빈 손 칸이 없어 못 함)";
        return "탐험할 새 땅 없음(걷기·파기 모두)";
    }

    // A: the order of a space's exits as choices — the way the character came in last, the others by how often they were
    // taken (never taken first; equal counts keep the map's order). The live run offered them by bearing, the most visited
    // exit first as often as not, and the exits come right after 'continue' in the list (D15).
    public static int[] ExitOrder(IList<(int visits, bool entrance)> exits)
    {
        var order = new int[exits.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => exits[a].entrance != exits[b].entrance ? exits[a].entrance.CompareTo(exits[b].entrance)
            : exits[a].visits != exits[b].visits ? exits[a].visits.CompareTo(exits[b].visits) : a.CompareTo(b));
        return order;
    }

    public readonly struct Cell : IEquatable<Cell>
    {
        public readonly int X, Y;
        public Cell(int x, int y) { X = x; Y = y; }
        public bool Equals(Cell other) => X == other.X && Y == other.Y;
        public override bool Equals(object other) => other is Cell c && Equals(c);
        public override int GetHashCode() => unchecked(X * 397 ^ Y);
        public override string ToString() => X + "," + Y;
    }
    public static readonly Cell[] Directions = { new Cell(1, 0), new Cell(-1, 0), new Cell(0, 1), new Cell(0, -1) };
    public static Cell Add(Cell a, Cell b) => new Cell(a.X + b.X, a.Y + b.Y);
    public static string Direction(Cell a, Cell b) => b.X > a.X ? "동" : b.X < a.X ? "서" : b.Y > a.Y ? "북" : "남";
    // the same step as an index into Directions (0 E, 1 W, 2 N, 3 S)
    public static int DirIndex(Cell a, Cell b) => b.X > a.X ? 0 : b.X < a.X ? 1 : b.Y > a.Y ? 2 : 3;
    public static List<Cell> Exits(Cell at, Cell? previous, Func<Cell, bool> walkable)
    {
        var exits = new List<Cell>();
        foreach (var d in Directions)
        {
            if ((d.X > 0 && at.X == int.MaxValue) || (d.X < 0 && at.X == int.MinValue) ||
                (d.Y > 0 && at.Y == int.MaxValue) || (d.Y < 0 && at.Y == int.MinValue)) continue;
            var n = Add(at, d);
            if ((!previous.HasValue || !n.Equals(previous.Value)) && walkable(n)) exits.Add(n);
        }
        return exits;
    }
    // Finite observed map, no distance or route-length ceiling. Unknown geometry is not an edge.
    // 이동 문 고침 M1 (2026-11-16): openToo — an observed cell the map holds as blocked that this search may still walk (a closed
    // door the walk opens and passes that is not written walkable in the stored map: a team door, a host-book door; K6). Only a
    // cell observed at all (unknown is still no edge); also as the goal itself. null: the search as before
    public static List<Cell> KnownPath(Cell start, Cell goal, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed = null, float tolerance = 0f, Func<Cell, bool> openToo = null)
        => KnownPathCapped(start, goal, observed, allowed, tolerance, openToo, int.MaxValue, out _, out _);

    // True when (x, y) lies inside any avoid circle without stepping strictly outward from a start inside that circle.
    public static bool AvoidTileBlocked((int x, int y, int r)[] avoidZones, int x, int y, float startX, float startY)
    {
        if (avoidZones == null || avoidZones.Length == 0) return false;
        for (int i = 0; i < avoidZones.Length; i++)
        {
            var z = avoidZones[i];
            long r2 = (long)z.r * z.r;
            long dx = x - z.x, dy = y - z.y;
            long d2 = dx * dx + dy * dy;
            if (d2 > r2) continue;
            double sdx = startX - z.x, sdy = startY - z.y;
            double s2 = sdx * sdx + sdy * sdy;
            if (s2 <= r2 && (double)d2 > s2) continue;
            return true;
        }
        return false;
    }

    // Order-sensitive hash of active avoid zone tuples for change detection during live walking.
    public static long AvoidZonesHash((int x, int y, int r)[] avoidZones)
    {
        if (avoidZones == null || avoidZones.Length == 0) return 0L;
        unchecked
        {
            long h = 1469598103934665603L;
            for (int i = 0; i < avoidZones.Length; i++)
            {
                h = (h ^ avoidZones[i].x) * 1099511628211L;
                h = (h ^ avoidZones[i].y) * 1099511628211L;
                h = (h ^ avoidZones[i].r) * 1099511628211L;
            }
            return h == 0L ? 1L : h;
        }
    }

    public const int WalkMaxCells = 6000;
    private const int TowardScratchKeepMax = 16384;
    private sealed class TowardScratch
    {
        public readonly Dictionary<Cell, Cell> Previous = new Dictionary<Cell, Cell>();
        public readonly Dictionary<Cell, int> G = new Dictionary<Cell, int>();
        public readonly List<(int f, int g, Cell c)> Heap = new List<(int f, int g, Cell c)>();
        public void Clear() { Previous.Clear(); G.Clear(); Heap.Clear(); }
    }
    [ThreadStatic] private static TowardScratch _towardScratch;

    // Checks whether at least one cell within tolerance can satisfy the goal test before starting a graph search.
    internal static bool HasReachableApproach(Cell goal, float tolerance, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed, Func<Cell, bool> openToo)
    {
        if (observed == null) return false;
        if (float.IsNaN(tolerance) || float.IsInfinity(tolerance) || tolerance > 16f) return true;
        if (!observed.ContainsKey(goal)) return false;
        double r2 = tolerance > 0f ? (double)(tolerance * tolerance) : 0d;
        int r = tolerance > 0f ? (int)Math.Floor(Math.Sqrt(r2)) : 0;
        for (int dy = -r; dy <= r; dy++)
        {
            long cy = (long)goal.Y + dy;
            if (cy < int.MinValue || cy > int.MaxValue) continue;
            for (int dx = -r; dx <= r; dx++)
            {
                if ((dx != 0 || dy != 0) && (double)dx * dx + (double)dy * dy > r2) continue;
                long cx = (long)goal.X + dx;
                if (cx < int.MinValue || cx > int.MaxValue) continue;
                var c = new Cell((int)cx, (int)cy);
                if (Approach(c, goal, tolerance, observed, allowed)) return true;
                if (openToo != null && c.Equals(goal) && observed.TryGetValue(c, out bool o) && (o || openToo(c)) && (allowed == null || allowed(c))) return true;
            }
        }
        return false;
    }

    // Two-pass known-tile pathfinding: first routes completely around active avoid zones (allowing outward escape from inside),
    // falling back to the unrestricted search only when no detour exists (e.g. target itself lies inside a zone).
    public static List<Cell> KnownPathAvoiding(
        Cell start, Cell goal, IDictionary<Cell, bool> observed,
        Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo,
        (int x, int y, int r)[] avoidZones, out bool usedFallback)
    {
        usedFallback = false;
        if (avoidZones != null && avoidZones.Length > 0)
        {
            if (!HasReachableApproach(goal, tolerance, observed, allowed, openToo)) return null;
            Func<Cell, bool> allowedAvoiding = n => (allowed == null || allowed(n)) && !AvoidTileBlocked(avoidZones, n.X, n.Y, start.X, start.Y);
            if (HasReachableApproach(goal, tolerance, observed, allowedAvoiding, openToo))
            {
                var detour = KnownPath(start, goal, observed, allowedAvoiding, tolerance, openToo);
                if (detour != null) return detour;
            }
            usedFallback = true;
        }
        return KnownPath(start, goal, observed, allowed, tolerance, openToo);
    }

    // Two-pass goal-directed A* avoiding active avoid zones, falling back to unrestricted A* if no detour exists.
    public static List<Cell> KnownPathTowardAvoiding(
        Cell start, Cell goal, IDictionary<Cell, bool> observed,
        Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo,
        (int x, int y, int r)[] avoidZones, int maxCells,
        out bool usedFallback, out bool capped, out int dequeued)
        => KnownPathTowardAvoiding(start, goal, observed, allowed, tolerance, openToo, avoidZones, maxCells, null, out usedFallback, out capped, out dequeued);

    // Two-pass goal-directed A* with optional directional edge filter avoiding active avoid zones.
    public static List<Cell> KnownPathTowardAvoiding(
        Cell start, Cell goal, IDictionary<Cell, bool> observed,
        Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo,
        (int x, int y, int r)[] avoidZones, int maxCells,
        Func<Cell, Cell, bool> edgeAllowed,
        out bool usedFallback, out bool capped, out int dequeued)
    {
        usedFallback = false; capped = false; dequeued = 0;
        if (maxCells <= 0) { capped = true; return null; }
        if (avoidZones == null || avoidZones.Length == 0)
            return KnownPathToward(start, goal, observed, allowed, tolerance, openToo, maxCells, edgeAllowed, out capped, out dequeued);
        if (!HasReachableApproach(goal, tolerance, observed, allowed, openToo)) return null;
        Func<Cell, bool> allowedAvoiding = n => (allowed == null || allowed(n)) && !AvoidTileBlocked(avoidZones, n.X, n.Y, start.X, start.Y);
        int d1 = 0;
        if (HasReachableApproach(goal, tolerance, observed, allowedAvoiding, openToo))
        {
            var detour = KnownPathToward(start, goal, observed, allowedAvoiding, tolerance, openToo, maxCells, edgeAllowed, out bool cap1, out d1);
            if (detour != null) { capped = cap1; dequeued = d1; return detour; }
        }
        usedFallback = true;
        var fallback = KnownPathToward(start, goal, observed, allowed, tolerance, openToo, maxCells, edgeAllowed, out bool cap2, out int d2);
        capped = cap2;
        dequeued = d1 + d2;
        return fallback;
    }

    // Capped BFS over observed cells with optional openToo overrides.
    public static List<Cell> KnownPathCapped(Cell start, Cell goal, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo, int maxCells, out bool capped, out int dequeued)
    {
        capped = false; dequeued = 0;
        if (maxCells <= 0) { capped = true; return null; }
        if (!HasReachableApproach(goal, tolerance, observed, allowed, openToo)) return null;
        var queue = new Queue<Cell>();
        var previous = new Dictionary<Cell, Cell>();
        var seen = new HashSet<Cell> { start };
        queue.Enqueue(start);
        while (queue.Count != 0)
        {
            if (dequeued >= maxCells) { capped = true; return null; }
            var at = queue.Dequeue(); dequeued++;
            if (Approach(at, goal, tolerance, observed, allowed)
                || (openToo != null && at.Equals(goal) && observed.TryGetValue(at, out bool go) && (go || openToo(at)) && (allowed == null || allowed(at))))
            {
                var path = new List<Cell>();
                while (!at.Equals(start)) { path.Add(at); at = previous[at]; }
                path.Reverse(); return path;
            }
            for (int di = 0; di < Directions.Length; di++)
            {
                var d = Directions[di];
                if ((d.X > 0 && at.X == int.MaxValue) || (d.X < 0 && at.X == int.MinValue) ||
                    (d.Y > 0 && at.Y == int.MaxValue) || (d.Y < 0 && at.Y == int.MinValue)) continue;
                var n = new Cell(at.X + d.X, at.Y + d.Y);
                if (observed.TryGetValue(n, out bool no) && (no || (openToo != null && openToo(n))) && (allowed == null || allowed(n)) && seen.Add(n))
                {
                    previous[n] = at; queue.Enqueue(n);
                }
            }
        }
        return null;
    }

    // Goal-directed A* over observed cells with thread-local scratch pooling and cell cap.
    public static List<Cell> KnownPathToward(Cell start, Cell goal, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo, int maxCells, out bool capped, out int dequeued)
        => KnownPathToward(start, goal, observed, allowed, tolerance, openToo, maxCells, null, out capped, out dequeued);

    // Goal-directed A* over observed cells with optional directional edge filter, thread-local scratch pooling, and cell cap.
    public static List<Cell> KnownPathToward(Cell start, Cell goal, IDictionary<Cell, bool> observed, Func<Cell, bool> allowed, float tolerance, Func<Cell, bool> openToo, int maxCells, Func<Cell, Cell, bool> edgeAllowed, out bool capped, out int dequeued)
    {
        capped = false; dequeued = 0;
        if (maxCells <= 0) { capped = true; return null; }
        if (!HasReachableApproach(goal, tolerance, observed, allowed, openToo)) return null;
        int cut = tolerance > 0f && !float.IsInfinity(tolerance) && !float.IsNaN(tolerance)
            ? (tolerance > int.MaxValue / 4 ? int.MaxValue / 2 : 2 * (int)Math.Ceiling(tolerance))
            : 0;
        var sc = _towardScratch;
        _towardScratch = null;
        if (sc == null) sc = new TowardScratch();
        try
        {
            var previous = sc.Previous;
            var g = sc.G;
            var heap = sc.Heap;
            g[start] = 0;
            PushToward(heap, (TowardHeuristic(start, goal, cut), 0, start));
            while (heap.Count != 0)
            {
                var e = PopToward(heap);
                var at = e.c;
                if (e.g != g[at]) continue;
                if (dequeued >= maxCells) { capped = true; return null; }
                dequeued++;
                if (Approach(at, goal, tolerance, observed, allowed)
                    || (openToo != null && at.Equals(goal) && observed.TryGetValue(at, out bool go) && (go || openToo(at)) && (allowed == null || allowed(at))))
                {
                    var path = new List<Cell>();
                    while (!at.Equals(start)) { path.Add(at); at = previous[at]; }
                    path.Reverse(); return path;
                }
                int ng = e.g + 1;
                for (int di = 0; di < Directions.Length; di++)
                {
                    var d = Directions[di];
                    if ((d.X > 0 && at.X == int.MaxValue) || (d.X < 0 && at.X == int.MinValue) ||
                        (d.Y > 0 && at.Y == int.MaxValue) || (d.Y < 0 && at.Y == int.MinValue)) continue;
                    var n = new Cell(at.X + d.X, at.Y + d.Y);
                    if (edgeAllowed != null && !edgeAllowed(at, n)) continue;
                    if (g.TryGetValue(n, out int og) && og <= ng) continue;
                    if (!observed.TryGetValue(n, out bool no) || (!no && (openToo == null || !openToo(n)))) continue;
                    if (allowed != null && !allowed(n)) continue;
                    g[n] = ng; previous[n] = at; PushToward(heap, (ng + TowardHeuristic(n, goal, cut), ng, n));
                }
            }
            return null;
        }
        finally
        {
            bool keep = sc.G.Count <= TowardScratchKeepMax && sc.Heap.Capacity <= TowardScratchKeepMax;
            sc.Clear();
            if (keep && _towardScratch == null) _towardScratch = sc;
        }
    }
    private static int TowardHeuristic(Cell c, Cell goal, int cut)
        => Math.Max(0, (int)Math.Min(int.MaxValue / 4, Math.Abs((long)c.X - goal.X) + Math.Abs((long)c.Y - goal.Y)) - cut);
    private static void PushToward(List<(int f, int g, Cell c)> heap, (int f, int g, Cell c) e)
    {
        heap.Add(e); int i = heap.Count - 1;
        while (i > 0) { int p = (i - 1) / 2; if (!Less(heap[i], heap[p])) break; var t = heap[i]; heap[i] = heap[p]; heap[p] = t; i = p; }
    }
    private static (int f, int g, Cell c) PopToward(List<(int f, int g, Cell c)> heap)
    {
        var top = heap[0]; var last = heap[heap.Count - 1]; heap.RemoveAt(heap.Count - 1);
        if (heap.Count > 0)
        {
            heap[0] = last; int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < heap.Count && Less(heap[l], heap[m])) m = l;
                if (r < heap.Count && Less(heap[r], heap[m])) m = r;
                if (m == i) break;
                var t = heap[i]; heap[i] = heap[m]; heap[m] = t; i = m;
            }
        }
        return top;
    }
    static bool Less((int f, int g, Cell c) a, (int f, int g, Cell c) b) => a.f != b.f ? a.f < b.f : a.g > b.g;
    // A blocked interaction target is never made walkable. Stop at an observed open
    // approach centre inside the caller's real interaction tolerance. Both cells at
    // a diagonal crossing must be open, so tolerance cannot reach through a wall.
    public static bool Approach(Cell at, Cell goal, float tolerance, IDictionary<Cell, bool> map, Func<Cell, bool> allowed)
    {
        if (at.Equals(goal)) return map.TryGetValue(at, out bool sameOpen) && sameOpen && (allowed == null || allowed(at));
        double dx = (double)goal.X - at.X, dy = (double)goal.Y - at.Y;
        if (tolerance <= 0f || dx * dx + dy * dy > tolerance * tolerance || !map.ContainsKey(goal)) return false;
        if (!map.TryGetValue(at, out bool open) || !open || (allowed != null && !allowed(at))) return false;
        int nx = Math.Abs(goal.X - at.X), ny = Math.Abs(goal.Y - at.Y);
        int sx = Math.Sign(dx), sy = Math.Sign(dy), ix = 0, iy = 0;
        var p = at;
        Func<Cell, bool> clear = q => q.Equals(goal) || (map.TryGetValue(q, out bool w) && w && (allowed == null || allowed(q)));
        while (ix < nx || iy < ny)
        {
            long decision = (1L + 2L * ix) * ny - (1L + 2L * iy) * nx;
            if (decision == 0)
            {
                if (!clear(new Cell(p.X + sx, p.Y)) || !clear(new Cell(p.X, p.Y + sy))) return false;
                p = new Cell(p.X + sx, p.Y + sy); ix++; iy++;
            }
            else if (decision < 0) { p = new Cell(p.X + sx, p.Y); ix++; }
            else { p = new Cell(p.X, p.Y + sy); iy++; }
            if (!clear(p)) return false;
        }
        return true;
    }

}

// 공간·출구 단위 이동 (2026-11-08, area-exit-design.md): the observed map is split into areas (rooms, wide caves,
// wide corridors) and narrow connectors. Only observed cells are used; unknown cells are neither wall nor floor.
// The caller supplies observed cell states and selects the exit.
public static class AIAreaRules
{
    // Thresholds — one place, to be tuned in live play (user decision 2026-11-08: start with the design values).
    public const int CoreClearance = 2;    // an area core cell has no blocked cell within 2 (width 5+)
    public const int NeckClearance = 1;    // width 3 (and 4) is a neck/corridor: cores need more than this
    public const int MinAreaCells = 9;     // smaller wide spots are part of the corridor
    public const int WindowRadius = 48;    // analysis window around the character (97x97 cells)
    public const int PocketCells = 8;      // an unlabeled dead pocket this small touching one area is that area's shape
    public const int MergeContact = 4;     // two cores joined by an opening this wide (or wider) are one area
    public const int NicheCells = 2;       // a dead side arm of a corridor this short is a niche, not a way

    public enum ExitKind { Connector, Contact, Frontier }
    public sealed class AreaExit
    {
        public ExitKind Kind;
        public AITravelRules.Cell Gate;    // the cell to walk to (connector/next-area cell, or the area's frontier cell)
        public readonly List<AITravelRules.Cell> Mouth = new List<AITravelRules.Cell>();   // every gate cell of this exit
        // 최종 검수 G3: the step out of the area at each Mouth cell (AITravelRules.Directions index: 0 E, 1 W, 2 N, 3 S);
        // an exit record is keyed by gate cell + this direction, so the way back through the same cell is another record
        public readonly List<int> MouthOut = new List<int>();
        public int GateOut;
        internal readonly HashSet<AITravelRules.Cell> MouthSet = new HashSet<AITravelRules.Cell>();
        public int Sector;                 // 0..7 from the area centre (E, NE, N, NW, W, SW, S, SE)
        public int ToArea = -1;            // a connector/contact leading into another area (local index)
        public bool Unexplored;            // leads to unknown cells
        public bool DeadEnd;               // a connector that ends with no other area and no unknown
        public bool Loop;                  // a connector that comes back into this same area at another mouth
        public int Connector = -1;
        public bool Has(AITravelRules.Cell c) => Gate.Equals(c) || MouthSet.Contains(c);
        public bool Near(AITravelRules.Cell c, int r)
        {
            for (int dx = -r; dx <= r; dx++) for (int dy = -r + Math.Abs(dx); dy <= r - Math.Abs(dx); dy++) if (MouthSet.Contains(new AITravelRules.Cell(c.X + dx, c.Y + dy))) return true;
            return false;
        }
    }
    public sealed class Area
    {
        public int Index;
        internal Map Owner;
        public int Count;                   // cells
        public bool Contains(AITravelRules.Cell c) => Owner != null && Owner.AreaIndex(c) == Index;
        public bool IsCore(AITravelRules.Cell c) => Contains(c) && Owner.CoreAt(c);
        internal readonly Dictionary<long, List<AreaExit>> ExitIndex = new Dictionary<long, List<AreaExit>>();
        public AITravelRules.Cell Centre;   // the core cell nearest the centroid
        public bool Junction;               // a corridor junction (small area)
        public readonly List<AreaExit> Exits = new List<AreaExit>();
    }
    // Where a connector meets an area: Inside is the connector cell, Outside the area cell next to it.
    public struct Opening { public AITravelRules.Cell Inside, Outside; public int Area; }
    public sealed class Connector
    {
        public int Index;
        public readonly HashSet<AITravelRules.Cell> Cells = new HashSet<AITravelRules.Cell>();
        public readonly HashSet<int> Areas = new HashSet<int>();
        public readonly List<Opening> Openings = new List<Opening>();
        public readonly List<AITravelRules.Cell> Edge = new List<AITravelRules.Cell>();   // cells next to unknown (or the window edge)
        public bool Unknown => Edge.Count > 0;
    }
    public sealed class Map
    {
        public readonly List<Area> Areas = new List<Area>();
        public readonly List<Connector> Connectors = new List<Connector>();
        public int Cells;
        internal int Ox, Oy, W; internal int[] AreaGrid, ConnectorGrid; internal bool[] CoreGrid;
        internal int[] ClearGrid;   // 검수 3 반영: the clearance the analysis worked with (its own array, kept; read by the tests only)
        internal int ClearanceAt(AITravelRules.Cell c) { int i = Idx(c); return i < 0 || ClearGrid == null ? -1 : ClearGrid[i]; }
        private int Idx(AITravelRules.Cell c) { int x = c.X - Ox, y = c.Y - Oy; return W == 0 || x < 0 || y < 0 || x >= W || y >= W ? -1 : y * W + x; }
        public int AreaIndex(AITravelRules.Cell c) { int i = Idx(c); return i < 0 || AreaGrid == null ? -1 : AreaGrid[i]; }
        public int ConnectorIndex(AITravelRules.Cell c) { int i = Idx(c); return i < 0 || ConnectorGrid == null ? -1 : ConnectorGrid[i]; }
        public Area AreaAt(AITravelRules.Cell c) { int i = AreaIndex(c); return i < 0 ? null : Areas[i]; }
        public Connector ConnectorAt(AITravelRules.Cell c) { int i = ConnectorIndex(c); return i < 0 ? null : Connectors[i]; }
        public bool CoreAt(AITravelRules.Cell c) { int i = Idx(c); return i >= 0 && CoreGrid != null && CoreGrid[i]; }
    }
    public static int SectorOf(AITravelRules.Cell from, AITravelRules.Cell to)
    {
        double a = Math.Atan2(to.Y - from.Y, to.X - from.X);
        int s = (int)Math.Round(a / (Math.PI / 4)); return ((s % 8) + 8) % 8;
    }
    public static int SectorGap(int a, int b) { int d = Math.Abs(a - b) % 8; return Math.Min(d, 8 - d); }
    public static readonly string[] SectorNames = { "동", "북동", "북", "북서", "서", "남서", "남", "남동" };

    // state(cell): true walkable, false blocked, null unknown. The window is centred on 'centre'.
    // 할당줄이기 alloc1 A4 (impl-5.md): the analysis's own per-cell arrays (the ones that do not go into the Map) are the thread's
    // arrays again, cleared to what a new array is (all 0 / false) before each use: the same steps, no 0.4 MB of new arrays
    // per analysis. One analysis at a time per thread (it calls no other analysis); the Map keeps only its own new arrays.
    internal static class Scratch
    {
        [ThreadStatic] static int[][] _ints;
        [ThreadStatic] static bool[][] _bools;
        [ThreadStatic] static sbyte[] _sb;
        internal static int[] Ints(int slot, int n)
        {
            var all = _ints ?? (_ints = new int[9][]);
            var a = all[slot];
            if (a == null || a.Length != n) all[slot] = a = new int[n]; else Array.Clear(a, 0, n);
            return a;
        }
        internal static bool[] Bools(int slot, int n)
        {
            var all = _bools ?? (_bools = new bool[3][]);
            var a = all[slot];
            if (a == null || a.Length != n) all[slot] = a = new bool[n]; else Array.Clear(a, 0, n);
            return a;
        }
        internal static sbyte[] SBytes(int n)
        {
            var a = _sb;
            if (a == null || a.Length != n) _sb = a = new sbyte[n]; else Array.Clear(a, 0, n);
            return a;
        }
    }
    public static Map Analyze(AITravelRules.Cell centre, Func<AITravelRules.Cell, bool?> state, int radius = WindowRadius)
    {
        int W = radius * 2 + 1, ox = centre.X - radius, oy = centre.Y - radius;
        var st = Scratch.SBytes(W * W);   // 할당줄이기 alloc1 A4: the window's states, the thread's array again (cleared)
        for (int iy = 0; iy < W; iy++) for (int ix = 0; ix < W; ix++) { bool? v = state(new AITravelRules.Cell(ox + ix, oy + iy)); st[iy * W + ix] = v == true ? (sbyte)1 : v == false ? (sbyte)0 : (sbyte)-1; }
        return Analyze(centre, st, radius);
    }
    // The observed map kept in 32x32 blocks: the analysis window is copied block by block (in play the map is large).
    public static Map Analyze(AITravelRules.Cell centre, ObservedGrid grid, int radius = WindowRadius)
    {
        int W = radius * 2 + 1;
        var st = Scratch.SBytes(W * W);   // alloc1 A4
        grid.Fill(centre.X - radius, centre.Y - radius, W, st);
        return Analyze(centre, st, radius);
    }
    // st: 1 walkable, 0 blocked, -1 unknown, row-major over the (2*radius+1)^2 window centred on 'centre'.
    private static Map Analyze(AITravelRules.Cell centre, sbyte[] st, int radius)
    {
        var map = new Map();
        int W = radius * 2 + 1, N = W * W, ox = centre.X - radius, oy = centre.Y - radius;
        map.Ox = ox; map.Oy = oy; map.W = W;
        int C0 = radius * W + radius;
        if (st[C0] != 1) return map;
        AITravelRules.Cell CellOf(int i) => new AITravelRules.Cell(ox + i % W, oy + i / W);
        var nb = new int[4];
        int Nb(int i) { int x = i % W, y = i / W, n = 0; if (x + 1 < W) nb[n++] = i + 1; if (x > 0) nb[n++] = i - 1; if (y + 1 < W) nb[n++] = i + W; if (y > 0) nb[n++] = i - W; return n; }
        bool UnknownNear(int i) { int x = i % W, y = i / W; if (x == 0 || y == 0 || x == W - 1 || y == W - 1) return true; return st[i + 1] == -1 || st[i - 1] == -1 || st[i + W] == -1 || st[i - W] == -1; }
        // 1. the walkable region connected to the character
        var walk = Scratch.Bools(0, N); var queue = Scratch.Ints(0, N); int head = 0, tail = 0; var cells = new List<int>();
        walk[C0] = true; queue[tail++] = C0;
        while (head < tail) { int c = queue[head++]; cells.Add(c); int n = Nb(c); for (int k = 0; k < n; k++) { int m = nb[k]; if (!walk[m] && st[m] == 1) { walk[m] = true; queue[tail++] = m; } } }
        map.Cells = cells.Count;
        // 2. clearance: steps to the nearest blocked cell, minus one (unknown is not blocked)
        var clear = new int[N]; for (int i = 0; i < N; i++) clear[i] = int.MaxValue / 4;
        head = tail = 0;
        foreach (int c in cells) { int n = Nb(c); for (int k = 0; k < n; k++) if (st[nb[k]] == 0) { clear[c] = 0; queue[tail++] = c; break; } }
        while (head < tail) { int c = queue[head++]; int n = Nb(c); for (int k = 0; k < n; k++) { int m = nb[k]; if (walk[m] && clear[m] > clear[c] + 1) { clear[m] = clear[c] + 1; queue[tail++] = m; } } }
        // 3. cores
        var core = Scratch.Ints(1, N); for (int i = 0; i < N; i++) core[i] = -1; int cores = 0;
        foreach (int s in cells)
        {
            if (clear[s] < CoreClearance || core[s] >= 0) continue;
            head = tail = 0; core[s] = cores; queue[tail++] = s;
            while (head < tail) { int c = queue[head++]; int n = Nb(c); for (int k = 0; k < n; k++) { int m = nb[k]; if (walk[m] && core[m] < 0 && clear[m] >= CoreClearance) { core[m] = cores; queue[tail++] = m; } } }
            cores++;
        }
        // 4. each core claims the free space around it (budget = its clearance), largest budget first (bucket queue):
        // wall bumps and corners become the area's shape, not exits
        var label = Scratch.Ints(2, N); var budget = Scratch.Ints(3, N); for (int i = 0; i < N; i++) { label[i] = -1; budget[i] = -1; }
        int maxB = 0; foreach (int c in cells) if (core[c] >= 0) maxB = Math.Max(maxB, Math.Min(clear[c], W));
        var buckets = new List<int>[maxB + 1]; for (int b = 0; b <= maxB; b++) buckets[b] = new List<int>();
        foreach (int c in cells) if (core[c] >= 0) { int b = Math.Min(clear[c], W); label[c] = core[c]; budget[c] = b; buckets[b].Add(c); }
        for (int b = maxB; b > 0; b--)
            for (int j = 0; j < buckets[b].Count; j++)
            {
                int c = buckets[b][j]; if (budget[c] != b) continue;
                int n = Nb(c);
                for (int k = 0; k < n; k++) { int m = nb[k]; if (!walk[m] || budget[m] >= b - 1) continue; budget[m] = b - 1; label[m] = label[c]; buckets[b - 1].Add(m); }
            }
        // 5. cores joined by a wide opening are one area
        var parent = new int[cores]; for (int i = 0; i < cores; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        var contact = new Dictionary<long, int>();
        foreach (int c in cells)
        {
            if (label[c] < 0) continue; int n = Nb(c);
            for (int k = 0; k < n; k++) { int m = nb[k]; if (label[m] < 0 || label[m] == label[c]) continue; int a = Math.Min(label[c], label[m]), b2 = Math.Max(label[c], label[m]); long key = ((long)a << 32) | (uint)b2; contact.TryGetValue(key, out int cnt); contact[key] = cnt + 1; break; }
        }
        foreach (var kv in contact) if (kv.Value >= MergeContact * 2) parent[Find((int)(kv.Key >> 32))] = Find((int)(kv.Key & 0xffffffff));
        // 6. areas (index order by first cell in row-major order), small ones dissolved
        var areaOf = new int[N]; for (int i = 0; i < N; i++) areaOf[i] = -1;
        var size = new Dictionary<int, int>(); var first = new Dictionary<int, int>();
        foreach (int c in cells) if (label[c] >= 0) { int r = Find(label[c]); size.TryGetValue(r, out int z); size[r] = z + 1; if (!first.ContainsKey(r) || c < first[r]) first[r] = c; }
        var roots = new List<int>(size.Keys); roots.Sort((x, y) => first[x].CompareTo(first[y]));
        var rootArea = new Dictionary<int, int>();
        foreach (int r in roots) if (size[r] >= MinAreaCells) { rootArea[r] = map.Areas.Count; map.Areas.Add(new Area { Index = map.Areas.Count }); }
        foreach (int c in cells) if (label[c] >= 0 && rootArea.TryGetValue(Find(label[c]), out int a)) areaOf[c] = a;
        // 7. the rest: an area's own shape, corridor junctions (small areas) and connectors (flat arrays: no per-cell hashing)
        var connOf = new int[N]; var compOf = Scratch.Ints(4, N); var openA = Scratch.Ints(5, N); var pieceA = Scratch.Ints(6, N); var clusterA = Scratch.Ints(7, N); var uStamp = Scratch.Ints(8, N);   // (connOf, areaOf, clear, coreGrid stay in the map: new)
        for (int i = 0; i < N; i++) { connOf[i] = -1; compOf[i] = -1; pieceA[i] = -1; clusterA[i] = -1; uStamp[i] = -1; }
        var sortedCells = new List<int>(cells); sortedCells.Sort();
        int compCount = 0;
        var comp = new List<int>(); var touch = new Dictionary<int, int>();
        var pieceSize = new List<int>(); var pieceWay = new List<bool>(); var pieceCluster = new List<int>(); var pieceMulti = new List<bool>();
        var clusterStart = new List<int>(); var clusterCells = new List<int>();
        var areasNear = new List<int>(); var piecesNear = new List<int>();
        foreach (int s in sortedCells)
        {
            if (areaOf[s] >= 0 || compOf[s] >= 0) continue;
            int ci = compCount++; comp.Clear(); touch.Clear(); bool unknown = false;
            head = tail = 0; compOf[s] = ci; queue[tail++] = s;
            while (head < tail)
            {
                int c = queue[head++]; comp.Add(c); unknown |= UnknownNear(c); bool counted = false;
                int n = Nb(c);
                for (int k = 0; k < n; k++)
                {
                    int m = nb[k];
                    if (areaOf[m] >= 0) { if (!counted) { touch.TryGetValue(areaOf[m], out int t); touch[areaOf[m]] = t + 1; counted = true; } }
                    else if (walk[m] && compOf[m] < 0) { compOf[m] = ci; queue[tail++] = m; }
                }
            }
            // part of one area's shape: a small dead pocket, or a wide continuation (opening at least MergeContact)
            if (touch.Count == 1)
            {
                int only = -1, len = 0; foreach (var kv in touch) { only = kv.Key; len = kv.Value; }
                if ((!unknown && comp.Count <= PocketCells) || len >= MergeContact) { foreach (int c in comp) areaOf[c] = only; continue; }
            }
            comp.Sort();
            foreach (int c in comp) { int o = 0, n = Nb(c); for (int k = 0; k < n; k++) { int m = nb[k]; if (compOf[m] == ci || areaOf[m] >= 0) o++; } openA[c] = o; }
            // corridor pieces (cells with fewer than three ways) and branching clusters (three or more)
            pieceSize.Clear(); pieceWay.Clear(); pieceCluster.Clear(); pieceMulti.Clear();
            foreach (int c0 in comp)
            {
                if (openA[c0] >= 3 || pieceA[c0] >= 0) continue;
                int p = pieceSize.Count; int sz = 0; bool way = false;
                head = tail = 0; pieceA[c0] = p; queue[tail++] = c0;
                while (head < tail)
                {
                    int c = queue[head++]; sz++; way |= UnknownNear(c); int n = Nb(c);
                    for (int k = 0; k < n; k++) { int m = nb[k]; if (areaOf[m] >= 0) way = true; else if (compOf[m] == ci && openA[m] < 3 && pieceA[m] < 0) { pieceA[m] = p; queue[tail++] = m; } }
                }
                pieceSize.Add(sz); pieceWay.Add(way); pieceCluster.Add(-1); pieceMulti.Add(false);
            }
            clusterStart.Clear(); clusterCells.Clear();
            foreach (int c0 in comp)
            {
                if (openA[c0] < 3 || clusterA[c0] >= 0) continue;
                int q = clusterStart.Count; clusterStart.Add(clusterCells.Count);
                head = tail = 0; clusterA[c0] = q; queue[tail++] = c0;
                while (head < tail)
                {
                    int c = queue[head++]; clusterCells.Add(c); int n = Nb(c);
                    for (int k = 0; k < n; k++)
                    {
                        int m = nb[k];
                        if (compOf[m] == ci && openA[m] >= 3 && clusterA[m] < 0) { clusterA[m] = q; queue[tail++] = m; }
                        else if (compOf[m] == ci && pieceA[m] >= 0) { int pp = pieceA[m]; if (pieceCluster[pp] < 0) pieceCluster[pp] = q; else if (pieceCluster[pp] != q) pieceMulti[pp] = true; }
                    }
                }
            }
            bool Niche(int p) => !pieceWay[p] && pieceSize[p] <= NicheCells && !pieceMulti[p];
            for (int q = 0; q < clusterStart.Count; q++)
            {
                int from = clusterStart[q], to = q + 1 < clusterStart.Count ? clusterStart[q + 1] : clusterCells.Count;
                // ways out of this branching spot: neighbouring areas, corridor arms (not niches), separate unknown edges
                areasNear.Clear(); piecesNear.Clear(); int unknownGroups = 0;
                for (int j = from; j < to; j++)
                {
                    int c = clusterCells[j], n = Nb(c);
                    for (int k = 0; k < n; k++)
                    {
                        int m = nb[k];
                        if (areaOf[m] >= 0) { if (!areasNear.Contains(areaOf[m])) areasNear.Add(areaOf[m]); }
                        else if (compOf[m] == ci && pieceA[m] >= 0 && !piecesNear.Contains(pieceA[m])) piecesNear.Add(pieceA[m]);
                    }
                    if (!UnknownNear(c) || uStamp[c] == q) continue;
                    unknownGroups++; head = tail = 0; uStamp[c] = q; queue[tail++] = c;
                    while (head < tail) { int x = queue[head++]; int nn = Nb(x); for (int k = 0; k < nn; k++) { int m = nb[k]; if (compOf[m] == ci && clusterA[m] == q && uStamp[m] != q && UnknownNear(m)) { uStamp[m] = q; queue[tail++] = m; } } }
                }
                int leads = areasNear.Count + unknownGroups;
                foreach (int pp in piecesNear) if (!Niche(pp)) leads++;
                if (leads < 3) continue;
                var area = new Area { Index = map.Areas.Count, Junction = true }; map.Areas.Add(area);
                for (int j = from; j < to; j++) areaOf[clusterCells[j]] = area.Index;
                foreach (int pp in piecesNear) if (Niche(pp)) foreach (int c in comp) if (pieceA[c] == pp) areaOf[c] = area.Index;
            }
            // connectors: the comp cells not taken by a junction, as connected pieces
            foreach (int s2 in comp)
            {
                if (areaOf[s2] >= 0 || connOf[s2] >= 0) continue;
                var conn = new Connector { Index = map.Connectors.Count }; map.Connectors.Add(conn);
                head = tail = 0; connOf[s2] = conn.Index; queue[tail++] = s2;
                while (head < tail)
                {
                    int c = queue[head++]; var cc = CellOf(c); conn.Cells.Add(cc); if (UnknownNear(c)) conn.Edge.Add(cc);
                    int n = Nb(c);
                    for (int k = 0; k < n; k++)
                    {
                        int m = nb[k];
                        if (areaOf[m] >= 0) { conn.Areas.Add(areaOf[m]); conn.Openings.Add(new Opening { Inside = cc, Outside = CellOf(m), Area = areaOf[m] }); }
                        else if (compOf[m] == ci && connOf[m] < 0) { connOf[m] = conn.Index; queue[tail++] = m; }
                    }
                }
            }
        }
        // materialise areas (counts, core flags and the centre: the core cell nearest the centroid, row-major on ties)
        var coreGrid = new bool[N]; int AN = map.Areas.Count; var sumX = new long[AN]; var sumY = new long[AN]; var cellsOf = new int[AN];
        foreach (int c in sortedCells)
        {
            int a = areaOf[c]; if (a < 0) continue;
            cellsOf[a]++; sumX[a] += c % W; sumY[a] += c / W;
            if (core[c] >= 0 || map.Areas[a].Junction) coreGrid[c] = true;
        }
        map.AreaGrid = areaOf; map.ConnectorGrid = connOf; map.CoreGrid = coreGrid; map.ClearGrid = clear;
        var bestD = new int[AN]; var bestI = new int[AN]; var bestCore = new bool[AN];
        for (int a = 0; a < AN; a++) { bestD[a] = int.MaxValue; bestI[a] = -1; map.Areas[a].Owner = map; map.Areas[a].Count = cellsOf[a]; }
        foreach (int c in sortedCells)
        {
            int a = areaOf[c]; if (a < 0) continue;
            int d = (int)(Math.Abs(c % W - Math.Round((double)sumX[a] / cellsOf[a])) + Math.Abs(c / W - Math.Round((double)sumY[a] / cellsOf[a])));
            if (coreGrid[c] && !bestCore[a] || coreGrid[c] == bestCore[a] && d < bestD[a]) { bestD[a] = d; bestI[a] = c; bestCore[a] = coreGrid[c]; }
        }
        for (int a = 0; a < AN; a++) map.Areas[a].Centre = CellOf(bestI[a]);
        // 8. exits of each area: one per connector mouth, per neighbouring area and per frontier sector (user decision 5)
        foreach (int c in sortedCells)
        {
            int a = areaOf[c]; if (a < 0) continue; var area = map.Areas[a]; var cc = CellOf(c); int n = Nb(c);
            for (int k = 0; k < n; k++)
            {
                int m = nb[k]; int dir = m == c + 1 ? 0 : m == c - 1 ? 1 : m == c + W ? 2 : 3;
                if (connOf[m] >= 0) KeepExit(area, ExitKind.Connector, connOf[m], CellOf(m), dir);
                else if (areaOf[m] >= 0 && areaOf[m] != a) KeepExit(area, ExitKind.Contact, areaOf[m], CellOf(m), dir);
                else if (st[m] == -1) KeepExit(area, ExitKind.Frontier, SectorOf(area.Centre, cc), cc, dir);
            }
            if (n < 4)   // the window edge
            {
                int x = c % W, y = c / W;
                KeepExit(area, ExitKind.Frontier, SectorOf(area.Centre, cc), cc, x == W - 1 ? 0 : x == 0 ? 1 : y == W - 1 ? 2 : 3);
            }
        }
        foreach (var area in map.Areas)
        {
            foreach (var e in area.Exits)
            {
                if (e.Kind != ExitKind.Frontier) e.Sector = SectorOf(area.Centre, e.Gate);
                if (e.Kind == ExitKind.Connector)
                {
                    var conn = map.Connectors[e.Connector]; foreach (int o in conn.Areas) if (o != area.Index) { e.ToArea = o; break; }
                    e.Loop = area.ExitIndex[Key(ExitKind.Connector, e.Connector)].Count > 1;
                    e.Unexplored = conn.Unknown; e.DeadEnd = e.ToArea < 0 && !conn.Unknown && !e.Loop;
                }
            }
            area.Exits.Sort((x, y) => x.Sector != y.Sector ? x.Sector.CompareTo(y.Sector) : x.Kind != y.Kind ? x.Kind.CompareTo(y.Kind) : Order(x.Gate, y.Gate));
        }
        return map;
    }
    private static int Order(AITravelRules.Cell a, AITravelRules.Cell b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X);
    // The gate of an exit is its cell nearest the area centre; every candidate cell is kept in Mouth.
    private static long Key(ExitKind kind, int key) => ((long)kind << 40) | (uint)key;
    private static void KeepExit(Area area, ExitKind kind, int key, AITravelRules.Cell gate, int dir)
    {
        long k = Key(kind, key);
        if (!area.ExitIndex.TryGetValue(k, out var list)) area.ExitIndex[k] = list = new List<AreaExit>();
        foreach (var e in list)
        {
            // one connector meeting this area at two separate mouths (a corridor looping back) is two exits
            if (kind == ExitKind.Connector && !e.Near(gate, 2)) continue;
            if (!e.MouthSet.Add(gate)) return;
            e.Mouth.Add(gate); e.MouthOut.Add(dir);
            int d = Dist(gate, area.Centre), old = Dist(e.Gate, area.Centre);
            if (d < old || d == old && Order(gate, e.Gate) < 0) { e.Gate = gate; e.GateOut = dir; }
            return;
        }
        var exit = new AreaExit { Kind = kind, Gate = gate, GateOut = dir, Connector = kind == ExitKind.Connector ? key : -1, ToArea = kind == ExitKind.Contact ? key : -1, Sector = kind == ExitKind.Frontier ? key : 0, Unexplored = kind == ExitKind.Frontier };
        exit.Mouth.Add(gate); exit.MouthOut.Add(dir); exit.MouthSet.Add(gate); area.Exits.Add(exit); list.Add(exit);
    }
    public static int Dist(AITravelRules.Cell a, AITravelRules.Cell b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
    // The way a run came into the area it stands in (TravelSkill.IsEntrance): the exit holding the last cell outside the area,
    // or the connector / neighbouring area that cell is in. lastOutside == at: not known.
    public static bool IsEntrance(Map map, AreaExit e, AITravelRules.Cell lastOutside, AITravelRules.Cell at)
    {
        if (map == null || e == null || lastOutside.Equals(at)) return false;
        if (e.Has(lastOutside)) return true;
        if (e.Kind == ExitKind.Connector) return map.ConnectorIndex(lastOutside) == e.Connector;
        return e.Kind == ExitKind.Contact && map.AreaIndex(lastOutside) == e.ToArea;
    }
    // travelpp-review-1 3 (9판 B3: 'neighbouring area (들어온 길)' 0 times in 72 contact-exit lines; the contact exit back, one
    // cell away, won on 'to the exit + to the head' 1 + 32): the last cell outside was set only on a connector cell, so a
    // step from one area straight into a neighbouring one (a contact) kept an older connector cell — AreaIndex -1 never
    // matched the contact exit. On entering an area from a cell of another area, that cell is the last cell outside.
    public static AITravelRules.Cell LastOutsideOnEntry(Map map, AITravelRules.Cell prev, AITravelRules.Cell lastOutside, int enteredIndex)
    {
        if (map == null) return lastOutside;
        int p = map.AreaIndex(prev);
        return p >= 0 && p != enteredIndex ? prev : lastOutside;
    }
    // 가방상자 실기5 검수 E (the chest grid: from the junction (-46,7) the north exit went (-46,8) → back to (-46,7), the east
    // exit (-45,7) → back; south and west went on): the side a crossing came in from when it arrives on the gate cell `here`
    // of the connector — the area cell beside it (an opening's Outside). The first opening on `here` was taken; a one-cell
    // connector between two areas has two openings on that one cell, and the first could be the far area's (the way on was
    // then read as the way back). The opening the walker came through: its Outside is the cell it stepped from (`prev`),
    // else it leads into the area being crossed (`fromArea`, its index in this map; -1 unknown), else the first as before.
    public static AITravelRules.Cell CrossEntry(Connector conn, AITravelRules.Cell here, AITravelRules.Cell prev, int fromArea)
    {
        bool any = false, ofArea = false; AITravelRules.Cell first = prev, area = prev;
        foreach (var o in conn.Openings)
        {
            if (!o.Inside.Equals(here)) continue;
            if (o.Outside.Equals(prev)) return prev;
            if (!any) { any = true; first = o.Outside; }
            if (!ofArea && fromArea >= 0 && o.Area == fromArea) { ofArea = true; area = o.Outside; }
        }
        return ofArea ? area : first;
    }

    // ---- following a connector (no exit choice is made here: a fork or a dead end is reported to the caller)
    public enum FollowKind { Way, Fork, DeadEnd, Loop, None }
    public sealed class Follow
    {
        public FollowKind Kind;
        public AITravelRules.Cell Target;   // the cell to walk to: the next area's first cell or the unknown edge ahead
        public int ToArea = -1;             // local index of the area the way leads into (-1 = unknown edge)
        public int Ways;
    }
    // The ways on along 'conn' from a walker that came from 'entry' and is heading through 'first'. A way is a
    // neighbouring area or a group of cells at the unknown edge; one is ahead when it is nearer to 'first' than to
    // 'entry' (ties count as ahead), so the parallel lane of a 2-4 wide corridor is not a way back.
    public static Follow FollowOn(Map map, Connector conn, AITravelRules.Cell entry, AITravelRules.Cell first)
    {
        var result = new Follow { Kind = FollowKind.None };
        if (conn == null) return result;
        var fromFirst = Distances(conn, first, default(AITravelRules.Cell), false);
        var fromEntry = Distances(conn, entry, first, true);
        var ways = new List<(int dFirst, AITravelRules.Cell target, int area)>();
        // openings into the same area side by side are one way (a wide mouth); a far mouth into the same area is another
        var groups = new List<(int area, List<Opening> list)>();
        foreach (var o in conn.Openings)
        {
            int g = groups.FindIndex(x => x.area == o.Area && x.list.Exists(p => Dist(p.Inside, o.Inside) <= 2));
            if (g < 0) groups.Add((o.Area, new List<Opening> { o })); else groups[g].list.Add(o);
        }
        foreach (var grp in groups)
        {
            int df = int.MaxValue, de = int.MaxValue; var target = grp.list[0].Outside;
            foreach (var o in grp.list)
            {
                if (fromFirst.TryGetValue(o.Inside, out int a) && a + 1 < df) { df = a + 1; target = o.Outside; }
                int b = o.Outside.Equals(entry) ? 0 : fromEntry.TryGetValue(o.Inside, out int x) ? x + 1 : int.MaxValue;
                de = Math.Min(de, b);
            }
            if (df != int.MaxValue && df <= de) ways.Add((df, target, grp.area));
        }
        // unknown-edge groups
        var edge = new HashSet<AITravelRules.Cell>(conn.Edge); var done = new HashSet<AITravelRules.Cell>();
        foreach (var e in conn.Edge)
        {
            if (!done.Add(e)) continue;
            var group = new List<AITravelRules.Cell> { e };
            for (int h = 0; h < group.Count; h++) foreach (var d in AITravelRules.Directions) { var n = AITravelRules.Add(group[h], d); if (edge.Contains(n) && done.Add(n)) group.Add(n); }
            int df = int.MaxValue, de = int.MaxValue; var target = e;
            foreach (var g in group)
            {
                if (fromFirst.TryGetValue(g, out int a) && a < df) { df = a; target = g; }
                if (fromEntry.TryGetValue(g, out int b) && b < de) de = b;
            }
            if (df != int.MaxValue && df <= de) ways.Add((df, target, -1));
        }
        result.Ways = ways.Count;
        if (ways.Count == 1) { result.Kind = FollowKind.Way; result.Target = ways[0].target; result.ToArea = ways[0].area; return result; }
        if (ways.Count > 1) { result.Kind = FollowKind.Fork; return result; }
        // nothing ahead: a ring of single cells (every cell has exactly two ways) is a loop, anything else a dead end
        bool ring = conn.Areas.Count == 0;
        foreach (var c in conn.Cells)
        {
            if (!ring) break;
            int n = 0; foreach (var d in AITravelRules.Directions) if (conn.Cells.Contains(AITravelRules.Add(c, d))) n++;
            ring = n == 2;
        }
        result.Kind = ring ? FollowKind.Loop : FollowKind.DeadEnd;
        return result;
    }
    // The walk along a connector from a cell to a target (a connector cell or the next area's first cell), inside the
    // connector only: a navigator given a far target could take a shorter way back through the area just left.
    public static List<AITravelRules.Cell> PathAlong(Connector conn, AITravelRules.Cell from, AITravelRules.Cell target)
    {
        var prev = new Dictionary<AITravelRules.Cell, AITravelRules.Cell>(); var q = new Queue<AITravelRules.Cell>();
        prev[from] = from; q.Enqueue(from);
        while (q.Count > 0)
        {
            var c = q.Dequeue(); if (c.Equals(target)) break;
            foreach (var d in AITravelRules.Directions) { var n = AITravelRules.Add(c, d); if ((conn.Cells.Contains(n) || n.Equals(target)) && !prev.ContainsKey(n)) { prev[n] = c; q.Enqueue(n); } }
        }
        var path = new List<AITravelRules.Cell>();
        if (!prev.ContainsKey(target)) return path;
        for (var c = target; !c.Equals(from); c = prev[c]) path.Add(c);
        path.Reverse(); return path;
    }
    public const int FollowLead = 4;   // the navigator is given the connector cell this many steps ahead
    private static Dictionary<AITravelRules.Cell, int> Distances(Connector conn, AITravelRules.Cell start, AITravelRules.Cell forbidden, bool forbid)
    {
        var dist = new Dictionary<AITravelRules.Cell, int>(); var q = new Queue<AITravelRules.Cell>();
        if (conn.Cells.Contains(start)) { dist[start] = 0; q.Enqueue(start); }
        else foreach (var d in AITravelRules.Directions) { var n = AITravelRules.Add(start, d); if (conn.Cells.Contains(n) && !(forbid && n.Equals(forbidden)) && !dist.ContainsKey(n)) { dist[n] = 1; q.Enqueue(n); } }
        while (q.Count > 0)
        {
            var c = q.Dequeue();
            foreach (var d in AITravelRules.Directions) { var n = AITravelRules.Add(c, d); if (conn.Cells.Contains(n) && !dist.ContainsKey(n) && !(forbid && n.Equals(forbidden))) { dist[n] = dist[c] + 1; q.Enqueue(n); } }
        }
        return dist;
    }
}

// Which area this is across recomputations and sessions. A new analysis inherits ids by the core cells it shares with
// the previous analysis (same world cells), or by a remembered area's anchor cell inside it (re-entry, reload). A
// split leaves the id with the larger part (larger areas pick first); a merge keeps the older id (the smallest id among
// the substantial overlaps). Ids are per character and world.
public sealed class AreaTracker
{
    public sealed class Known { public int Id, Visits, Seq; public AITravelRules.Cell Anchor; }
    public readonly Dictionary<int, Known> Areas = new Dictionary<int, Known>();
    public int NextId = 1, Seq;
    public const int MaxAreas = 1000;   // memory bound (least recently seen dropped)
    private AIAreaRules.Map _prev; private Dictionary<int, int> _prevIds;
    public void Reset() { Areas.Clear(); NextId = 1; Seq = 0; _prev = null; _prevIds = null; }
    // local index -> id
    public Dictionary<int, int> Assign(AIAreaRules.Map map)
    {
        var result = new Dictionary<int, int>(); var taken = new HashSet<int>();
        var votes = new Dictionary<int, int>[map.Areas.Count];
        for (int a = 0; a < votes.Length; a++) votes[a] = new Dictionary<int, int>();
        if (map.AreaGrid != null && _prev != null && _prev.AreaGrid != null)
        {
            int W = map.W, dx = map.Ox - _prev.Ox, dy = map.Oy - _prev.Oy, PW = _prev.W;
            for (int i = 0; i < map.AreaGrid.Length; i++)
            {
                int a = map.AreaGrid[i]; if (a < 0 || !map.CoreGrid[i]) continue;
                int px = i % W + dx, py = i / W + dy; if (px < 0 || py < 0 || px >= PW || py >= PW) continue;
                int pa = _prev.AreaGrid[py * PW + px]; if (pa < 0 || !_prevIds.TryGetValue(pa, out int pid)) continue;
                votes[a].TryGetValue(pid, out int v); votes[a][pid] = v + 1;
            }
        }
        foreach (var k in Areas.Values) { int a = map.AreaIndex(k.Anchor); if (a >= 0 && !votes[a].ContainsKey(k.Id)) votes[a][k.Id] = 1; }
        var order = new List<AIAreaRules.Area>(map.Areas); order.Sort((x, y) => y.Count != x.Count ? y.Count.CompareTo(x.Count) : x.Index.CompareTo(y.Index));
        foreach (var area in order)
        {
            int max = 0; foreach (var kv in votes[area.Index]) if (!taken.Contains(kv.Key) && Areas.ContainsKey(kv.Key)) max = Math.Max(max, kv.Value);
            int best = -1; foreach (var kv in votes[area.Index]) if (!taken.Contains(kv.Key) && Areas.ContainsKey(kv.Key) && kv.Value * 4 >= max && (best < 0 || kv.Key < best)) best = kv.Key;
            if (best < 0) { best = NextId++; Areas[best] = new Known { Id = best, Anchor = area.Centre }; }
            var known = Areas[best]; taken.Add(best); known.Seq = ++Seq;
            if (map.AreaIndex(known.Anchor) != area.Index) known.Anchor = area.Centre;
            result[area.Index] = best;
        }
        while (Areas.Count > MaxAreas) { int oldest = -1, s = int.MaxValue; foreach (var k in Areas.Values) if (k.Seq < s) { s = k.Seq; oldest = k.Id; } Areas.Remove(oldest); }
        _prev = map; _prevIds = result;
        return result;
    }
}

// The observed walkability in 32x32 blocks (-1 unknown, 0 blocked, 1 walkable): a copy of AITravel's map for the area
// analysis, which reads a whole window at once.
public sealed class ObservedGrid
{
    private const int S = 32;
    private readonly Dictionary<long, sbyte[]> _blocks = new Dictionary<long, sbyte[]>();
    private readonly HashSet<AITravelRules.Cell> _connSeen = new HashSet<AITravelRules.Cell>();
    private readonly Queue<AITravelRules.Cell> _connQueue = new Queue<AITravelRules.Cell>();
    private static int Block(int v) => v >= 0 ? v / S : (int)(((long)v - S + 1) / S);
    private static long Key(int bx, int by) => ((long)bx << 32) | (uint)by;
    public void Clear() => _blocks.Clear();
    public void Set(AITravelRules.Cell c, bool walkable)
    {
        int bx = Block(c.X), by = Block(c.Y); long key = Key(bx, by);
        if (!_blocks.TryGetValue(key, out var b)) { b = new sbyte[S * S]; for (int i = 0; i < b.Length; i++) b[i] = -1; _blocks[key] = b; }
        b[(int)((long)c.Y - (long)by * S) * S + (int)((long)c.X - (long)bx * S)] = walkable ? (sbyte)1 : (sbyte)0;
    }
    public void Fill(int ox, int oy, int W, sbyte[] st)
    {
        for (int i = 0; i < st.Length; i++) st[i] = -1;
        int bx0 = Block(ox), bx1 = Block(ox + W - 1), by0 = Block(oy), by1 = Block(oy + W - 1);
        for (int by = by0; by <= by1; by++)
            for (int bx = bx0; bx <= bx1; bx++)
            {
                if (!_blocks.TryGetValue(Key(bx, by), out var b)) continue;
                int x0 = Math.Max(ox, bx * S), x1 = Math.Min(ox + W - 1, bx * S + S - 1), y0 = Math.Max(oy, by * S), y1 = Math.Min(oy + W - 1, by * S + S - 1);
                for (int y = y0; y <= y1; y++)
                {
                    int src = (y - by * S) * S + (x0 - bx * S), dst = (y - oy) * W + (x0 - ox);
                    Array.Copy(b, src, st, dst, x1 - x0 + 1);
                }
            }
    }

    // Returns the observed state of (x, y): -1 unknown, 0 blocked, 1 walkable.
    public sbyte Get(int x, int y)
    {
        int bx = Block(x), by = Block(y);
        if (!_blocks.TryGetValue(Key(bx, by), out var b)) return -1;
        return b[(int)((long)y - (long)by * S) * S + (int)((long)x - (long)bx * S)];
    }

    // Counts never-observed (-1) tiles directly connected to (x, y) via 4-way unobserved steps.
    public int CountConnectedUnknown(int x, int y, int maxRadius = 8, int cap = 64)
    {
        if (cap <= 0 || maxRadius <= 0) return 0;
        int seedCount = 0;
        int sx0 = 0, sy0 = 0, sx1 = 0, sy1 = 0, sx2 = 0, sy2 = 0, sx3 = 0, sy3 = 0;
        if (x < int.MaxValue && Get(x + 1, y) < 0) { sx0 = x + 1; sy0 = y; seedCount++; }
        if (x > int.MinValue && Get(x - 1, y) < 0)
        {
            if (seedCount == 0) { sx0 = x - 1; sy0 = y; } else { sx1 = x - 1; sy1 = y; }
            seedCount++;
        }
        if (y < int.MaxValue && Get(x, y + 1) < 0)
        {
            if (seedCount == 0) { sx0 = x; sy0 = y + 1; }
            else if (seedCount == 1) { sx1 = x; sy1 = y + 1; }
            else { sx2 = x; sy2 = y + 1; }
            seedCount++;
        }
        if (y > int.MinValue && Get(x, y - 1) < 0)
        {
            if (seedCount == 0) { sx0 = x; sy0 = y - 1; }
            else if (seedCount == 1) { sx1 = x; sy1 = y - 1; }
            else if (seedCount == 2) { sx2 = x; sy2 = y - 1; }
            else { sx3 = x; sy3 = y - 1; }
            seedCount++;
        }
        if (seedCount == 0) return 0;

        var seen = _connSeen;
        var q = _connQueue;
        seen.Clear();
        q.Clear();
        void EnqueueSeed(int nx, int ny)
        {
            if (seen.Count >= cap) return;
            var c = new AITravelRules.Cell(nx, ny);
            if (seen.Add(c)) q.Enqueue(c);
        }
        EnqueueSeed(sx0, sy0);
        if (seedCount > 1) EnqueueSeed(sx1, sy1);
        if (seedCount > 2) EnqueueSeed(sx2, sy2);
        if (seedCount > 3) EnqueueSeed(sx3, sy3);

        while (q.Count > 0 && seen.Count < cap)
        {
            var cur = q.Dequeue();
            for (int d = 0; d < 4; d++)
            {
                var step = AITravelRules.Directions[d];
                if ((step.X > 0 && cur.X == int.MaxValue) || (step.X < 0 && cur.X == int.MinValue) ||
                    (step.Y > 0 && cur.Y == int.MaxValue) || (step.Y < 0 && cur.Y == int.MinValue)) continue;
                int nx = cur.X + step.X, ny = cur.Y + step.Y;
                if (Math.Max(Math.Abs((long)nx - x), Math.Abs((long)ny - y)) > maxRadius) continue;
                var next = new AITravelRules.Cell(nx, ny);
                if (seen.Contains(next) || Get(nx, ny) >= 0) continue;
                seen.Add(next);
                if (seen.Count >= cap) { q.Clear(); seen.Clear(); return cap; }
                q.Enqueue(next);
            }
        }
        int total = seen.Count;
        q.Clear();
        seen.Clear();
        return total;
    }

    // Returns true when at least one never-observed (-1) tile lies inside [x0..x1] x [y0..y1] within the axis-aligned forward 45-degree cone (forward > 0 && |perp| <= forward).
    public bool HasForwardUnknown(int x, int y, int dx, int dy, int x0, int y0, int x1, int y1)
    {
        if ((dx == 0) == (dy == 0) || x0 > x1 || y0 > y1) return false;
        if (dx > 0) { if (x == int.MaxValue) return false; x0 = Math.Max(x0, x + 1); }
        else if (dx < 0) { if (x == int.MinValue) return false; x1 = Math.Min(x1, x - 1); }
        else if (dy > 0) { if (y == int.MaxValue) return false; y0 = Math.Max(y0, y + 1); }
        else { if (y == int.MinValue) return false; y1 = Math.Min(y1, y - 1); }
        if (x0 > x1 || y0 > y1) return false;
        int bx0 = Block(x0), bx1 = Block(x1), by0 = Block(y0), by1 = Block(y1);
        for (int by = by0; by <= by1; by++)
        {
            int iy0 = Math.Max(y0, by * S), iy1 = Math.Min(y1, by * S + S - 1);
            for (int bx = bx0; bx <= bx1; bx++)
            {
                int ix0 = Math.Max(x0, bx * S), ix1 = Math.Min(x1, bx * S + S - 1);
                long maxFwd, minPerp;
                if (dx != 0)
                {
                    maxFwd = dx > 0 ? (long)ix1 - x : (long)x - ix0;
                    minPerp = y < iy0 ? (long)iy0 - y : y > iy1 ? (long)y - iy1 : 0L;
                }
                else
                {
                    maxFwd = dy > 0 ? (long)iy1 - y : (long)y - iy0;
                    minPerp = x < ix0 ? (long)ix0 - x : x > ix1 ? (long)x - ix1 : 0L;
                }
                if (maxFwd <= 0 || minPerp > maxFwd) continue;
                if (!_blocks.TryGetValue(Key(bx, by), out var b)) return true;
                for (int cy = iy0; cy <= iy1; cy++)
                {
                    long loX, hiX;
                    if (dx != 0)
                    {
                        long perp = Math.Abs((long)cy - y);
                        loX = dx > 0 ? Math.Max((long)ix0, (long)x + perp) : ix0;
                        hiX = dx < 0 ? Math.Min((long)ix1, (long)x - perp) : ix1;
                    }
                    else
                    {
                        long fwd = dy > 0 ? (long)cy - y : (long)y - cy;
                        if (fwd <= 0) continue;
                        loX = Math.Max((long)ix0, (long)x - fwd);
                        hiX = Math.Min((long)ix1, (long)x + fwd);
                    }
                    if (loX > hiX) continue;
                    int row = (cy - by * S) * S + (int)(loX - (long)bx * S);
                    int len = (int)(hiX - loX) + 1;
                    for (int i = 0; i < len; i++) if (b[row + i] < 0) return true;
                }
            }
        }
        return false;
    }

    // Scans [x0..x1] x [y0..y1] once, returning total never-observed (-1) tiles when at least one lies in the axis-aligned forward 45-degree cone, else 0.
    public int ForwardAndTotalNovelty(int x, int y, int dx, int dy, int x0, int y0, int x1, int y1)
    {
        if ((dx == 0) == (dy == 0) || x0 > x1 || y0 > y1) return 0;
        int bx0 = Block(x0), bx1 = Block(x1), by0 = Block(y0), by1 = Block(y1);
        int unknown = 0;
        bool hasFwd = false;
        for (int by = by0; by <= by1; by++)
        {
            int iy0 = Math.Max(y0, by * S), iy1 = Math.Min(y1, by * S + S - 1);
            int h = iy1 - iy0 + 1;
            for (int bx = bx0; bx <= bx1; bx++)
            {
                int ix0 = Math.Max(x0, bx * S), ix1 = Math.Min(x1, bx * S + S - 1);
                int w = ix1 - ix0 + 1;
                bool blockMayHitCone = false;
                if (!hasFwd)
                {
                    long maxFwd, minPerp;
                    if (dx != 0)
                    {
                        maxFwd = dx > 0 ? (long)ix1 - x : (long)x - ix0;
                        minPerp = y < iy0 ? (long)iy0 - y : y > iy1 ? (long)y - iy1 : 0L;
                    }
                    else
                    {
                        maxFwd = dy > 0 ? (long)iy1 - y : (long)y - iy0;
                        minPerp = x < ix0 ? (long)ix0 - x : x > ix1 ? (long)x - ix1 : 0L;
                    }
                    blockMayHitCone = maxFwd > 0 && minPerp <= maxFwd;
                }
                if (!_blocks.TryGetValue(Key(bx, by), out var b))
                {
                    unknown += w * h;
                    if (blockMayHitCone) hasFwd = true;
                    continue;
                }
                int ox = ix0 - bx * S;
                if (!blockMayHitCone)
                {
                    for (int cy = iy0; cy <= iy1; cy++)
                    {
                        int row = (cy - by * S) * S + ox;
                        for (int i = 0; i < w; i++) if (b[row + i] < 0) unknown++;
                    }
                    continue;
                }
                for (int cy = iy0; cy <= iy1; cy++)
                {
                    int row = (cy - by * S) * S + ox;
                    if (hasFwd)
                    {
                        for (int i = 0; i < w; i++) if (b[row + i] < 0) unknown++;
                        continue;
                    }
                    long loX, hiX;
                    if (dx != 0)
                    {
                        long minStep = Math.Max(1L, Math.Abs((long)cy - y));
                        loX = dx > 0 ? Math.Max((long)ix0, (long)x + minStep) : ix0;
                        hiX = dx < 0 ? Math.Min((long)ix1, (long)x - minStep) : ix1;
                    }
                    else
                    {
                        long fwd = dy > 0 ? (long)cy - y : (long)y - cy;
                        if (fwd <= 0)
                        {
                            for (int i = 0; i < w; i++) if (b[row + i] < 0) unknown++;
                            continue;
                        }
                        loX = Math.Max((long)ix0, (long)x - fwd);
                        hiX = Math.Min((long)ix1, (long)x + fwd);
                    }
                    if (loX > hiX)
                    {
                        for (int i = 0; i < w; i++) if (b[row + i] < 0) unknown++;
                        continue;
                    }
                    int c0 = (int)(loX - ix0), c1 = (int)(hiX - ix0);
                    for (int i = 0; i < c0; i++) if (b[row + i] < 0) unknown++;
                    for (int i = c0; i <= c1; i++) if (b[row + i] < 0) { unknown++; hasFwd = true; }
                    for (int i = c1 + 1; i < w; i++) if (b[row + i] < 0) unknown++;
                }
            }
        }
        return hasFwd ? unknown : 0;
    }

    // Counts never-observed (-1) tiles inside the inclusive rectangle [x0..x1] x [y0..y1] without chunk cap.
    public int CountUnknown(int x0, int y0, int x1, int y1)
    {
        if (x0 > x1 || y0 > y1) return 0;
        int bx0 = Block(x0), bx1 = Block(x1), by0 = Block(y0), by1 = Block(y1);
        int unknown = 0;
        for (int by = by0; by <= by1; by++)
        {
            int iy0 = Math.Max(y0, by * S), iy1 = Math.Min(y1, by * S + S - 1);
            int dy = iy1 - iy0 + 1;
            for (int bx = bx0; bx <= bx1; bx++)
            {
                int ix0 = Math.Max(x0, bx * S), ix1 = Math.Min(x1, bx * S + S - 1);
                int dx = ix1 - ix0 + 1;
                if (!_blocks.TryGetValue(Key(bx, by), out var b)) { unknown += dx * dy; continue; }
                int ox = ix0 - bx * S;
                for (int y = iy0; y <= iy1; y++)
                {
                    int row = (y - by * S) * S + ox;
                    for (int i = 0; i < dx; i++) if (b[row + i] < 0) unknown++;
                }
            }
        }
        return unknown;
    }
}
