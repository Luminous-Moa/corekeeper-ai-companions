using System;
using System.Collections.Generic;

// 폭발 벽 '한 번 치고 물러나 터뜨리기' 1차 (2026-11-12, work/2026-11/2026-11-11-채집스크립트/explosive-detonate-design.md 개정 2).
// The pure rules of DetonateSkill (AIDetonate.cs): the cluster of explosive walls one hit may set off, where to stand
// and where to back off to, the judge before the hit, the end of the wait, and the move filter of the blast zone.
// Cells are (x, y) tile coordinates; distances are between tile centres.
public static class AIDetonateRules
{
    // ---- constants (0절). Measured: swing start -> wall gone 2.7 s, -> damage 3.1~3.2 s (live-result-4 e2a·e2b).
    public const float DefaultRadius = 2.0f;   // ExplosionCD.radius of ExplosiveWallExplosion (DMGPROBE e2a·e2b)
    public const float CellPad = 0.75f;        // M7: about half a cell diagonal (a chest exactly 2.0 tiles away broke)
    public const float Margin = 1.0f;          // the safe tile is this much beyond the linked reach
    public const float TRun = 1.5f;            // M4: first swing -> standing safe (half the measured 2.7 s)
    public const float StartDelay = 0.4f;      // the game cooldown after a swing (e2b.log:169), taken off TRun
    public const float Speed = 4.0f;           // tiles/s for the time check (measured 4.5~5.8, code 5.7)
    public const float TWaitMeasured = 3.2f;   // M4: the latest measured damage after the first swing
    public const float TWaitPad = 1.0f;
    public const float SettleAfterAll = 0.6f;  // M6: wall gone -> damage was 0.5 s
    public const float FailSafe = 5.0f;        // R3: the lock's breakdown guard, never before the wait's end
    public static readonly bool PeopleProtect = false;   // 사용자 결정 2026-11-13: people and other AI characters near the cluster no longer refuse the hit (Judge)
    public const float PeopleNear = 10f;       // M9: anyone within this of any cluster wall: no hit
    public const float PeopleApproachRange = 20f, PeopleApproachDelta = 1.0f;
    public const float HpMin = 0.7f;
    public const float EnemyNear = 8f;         // S1: P.DangerTiles of the gather script
    public const int ScanRadius = 10;          // tiles read around E for the cluster and the retreat search
    public const int WatchScan = 30;           // 검수 반영 4 (2-4): the watch's lit cluster reads farther (it searches no way of its own)
    public const float UnreadMinHistory = 1.0f;

    public static float RLink(float radius) => radius + CellPad;
    public static float DSafe(float radius) => RLink(radius) + Margin;
    public static float WalkBudget => TRun - StartDelay;                 // 1.1 s
    public static float MaxRetreatTiles => Speed * WalkBudget;           // 4.4 tiles
    public static float TWait(float dataSeconds) => Math.Max(TWaitMeasured, dataSeconds > 0f ? dataSeconds : 0f) + TWaitPad;

    public static float Dist((int x, int y) a, (int x, int y) b) { float dx = a.x - b.x, dy = a.y - b.y; return (float)Math.Sqrt(dx * dx + dy * dy); }
    public static float Dist(float ax, float ay, (int x, int y) b) { float dx = ax - b.x, dy = ay - b.y; return (float)Math.Sqrt(dx * dx + dy * dy); }

    // The smallest distance from (x, y) to any cell of the list (+inf for an empty list).
    public static float MinDist(float x, float y, IList<(int x, int y)> cells)
    {
        float best = float.PositiveInfinity;
        foreach (var c in cells) { float d = Dist(x, y, c); if (d < best) best = d; }
        return best;
    }

    // The explosive walls one hit on e may set off: from e, every explosive wall within rLink of a wall already taken.
    // overflow = a member lies on the edge of the read square (scan): more may lie beyond, the cluster is not known.
    public static List<(int x, int y)> Cluster((int x, int y) e, Func<(int x, int y), bool> isExplosive, float rLink, int scan, out bool overflow)
        => ClusterInView(e, null, isExplosive, rLink, scan, out overflow, out _);

    // Builds the explosive cluster around e using only cells accepted by inView.
    // Any cell within rLink of a cluster member that fails inView sets outOfView without querying isExplosive.
    public static List<(int x, int y)> ClusterInView(
        (int x, int y) e,
        Func<(int x, int y), bool> inView,
        Func<(int x, int y), bool> isExplosive,
        float rLink,
        int scan,
        out bool overflow,
        out bool outOfView)
    {
        overflow = false;
        outOfView = false;
        var res = new List<(int x, int y)> { e };
        var seen = new HashSet<(int x, int y)> { e };
        if (inView != null && !inView(e))
        {
            outOfView = true;
            return res;
        }
        int reach = (int)Math.Ceiling(rLink);
        for (int i = 0; i < res.Count; i++)
        {
            var c = res[i];
            if (Math.Abs(c.x - e.x) >= scan || Math.Abs(c.y - e.y) >= scan) overflow = true;
            for (int dx = -reach; dx <= reach; dx++)
                for (int dy = -reach; dy <= reach; dy++)
                {
                    var n = (c.x + dx, c.y + dy);
                    if (seen.Contains(n) || Dist(c, n) > rLink) continue;
                    if (Math.Abs(n.Item1 - e.x) > scan || Math.Abs(n.Item2 - e.y) > scan) continue;
                    if (inView != null && !inView(n))
                    {
                        outOfView = true;
                        continue;
                    }
                    if (!isExplosive(n)) continue;
                    seen.Add(n); res.Add(n);
                }
        }
        return res;
    }

    // Returns true only when every cell within checkRadius of every cluster member satisfies inView.
    public static bool ClusterPerimeterInView(
        IList<(int x, int y)> cluster,
        float checkRadius,
        Func<(int x, int y), bool> inView)
    {
        if (cluster == null || cluster.Count == 0 || inView == null) return false;
        int br = (int)Math.Ceiling(checkRadius);
        var checkedCells = new HashSet<(int x, int y)>();
        foreach (var c in cluster)
            for (int dx = -br; dx <= br; dx++)
                for (int dy = -br; dy <= br; dy++)
                {
                    var t = (c.x + dx, c.y + dy);
                    if (Dist(c, t) > checkRadius) continue;
                    if (!checkedCells.Add(t)) continue;
                    if (!inView(t)) return false;
                }
        return true;
    }

    // ---- 2차 C2: the watch of lit walls (detonate2-design 1-1). Times are seconds of the server world clock.
    public const float WatchEvery = 0.1f;        // one read of every lit wall for all characters
    public const float EstPad = 0.2f;            // the estimate's pad: anticipation − (now − first seen) − 0.2
    public const float ReadPad = 0.1f;           // R1: a read above anticipation − (now − first seen) + 0.1 is not taken
    public const float ChainLink = 0.31f;        // ch20: one chain link (wall gone -> the next one gone)
    public const float ClosedMarkKeep = 60f;     // G2: a closed wall is not opened again (same entity, no state 0 seen) for this long
    public const float DefaultAnticipation = 2.5f;   // the natural wall's measured anticipation when the data gives none

    // The cluster as Cluster, with the chain depth: the most R_link links from e to a member (2-5).
    public static List<(int x, int y)> Cluster((int x, int y) e, Func<(int x, int y), bool> isExplosive, float rLink, int scan, out bool overflow, out int hops)
    {
        var res = Cluster(e, isExplosive, rLink, scan, out overflow);
        var depth = new Dictionary<(int x, int y), int> { [e] = 0 };
        var q = new Queue<(int x, int y)>(); q.Enqueue(e);
        var members = new HashSet<(int x, int y)>(res);
        hops = 0;
        while (q.Count > 0)
        {
            var c = q.Dequeue();
            foreach (var n in res)
            {
                if (depth.ContainsKey(n) || Dist(c, n) > rLink) continue;
                depth[n] = depth[c] + 1; if (depth[n] > hops) hops = depth[n];
                q.Enqueue(n);
            }
        }
        return res;
    }

    // The time left before the lit wall goes (1-1, G1, R1): the game's timer when it is running and its value lies in
    // [0, anticipation − since + 0.1] (the wall was lit before it was first seen, so no more can be left); otherwise the
    // estimate anticipation − since − 0.2 (never below 0). since: seconds from first seen to now.
    public static float BlastLeft(bool readOk, bool running, float read, float anticipation, float since, out bool usedRead)
    {
        float est = Math.Max(0f, anticipation - since - EstPad);
        usedRead = readOk && running && read >= 0f && read <= anticipation - since + ReadPad;
        return usedRead ? read : est;
    }
    public static float Estimate(float anticipation, float since) => Math.Max(0f, anticipation - since - EstPad);

    // ---- fix13 (기준판 13 L8, live-result.md 결함 1): the timer's clock.
    // The game starts and tests ExplodeStateCD.internalTimer with the server simulation group's time, which netcode pushes
    // as NetworkTime.ElapsedNetworkTime (NetcodeServerRateManager: += fixed step × ticks run). A long frame runs fewer ticks
    // than its time (the rest is dropped), so that clock falls behind World.Time.ElapsedTime for good and the gap grows
    // through a session (12판 0.13~0.84 s, 13판 L8 2.2 s: GetRemainingTime(world time) read 0.24 for a wall that went off
    // 2.46 s later). The timer is read with the simulation clock; the world clock stays for every span the watch measures.
    // The simulation clock from the server tick when ElapsedNetworkTime cannot be read: ticks / tick rate (-1: no rate).
    public static double SimSeconds(uint tickIndex, int tickRate) => tickRate > 0 ? tickIndex / (double)tickRate : -1.0;
    public const float FreshGap = 0.5f;   // a wall first seen at most this long after the watch's last read was lit within it
    public const float SkewTol = 0.15f;   // a read this far below what can be left is off (another clock): the estimate

    // BlastLeft with the floor of a fresh sight: a wall first seen litWithin (world) seconds after the watch's last read
    // (-1: not known) was lit since that read, so at least anticipation − (since + litWithin) is left (the simulation clock
    // never runs faster than the world clock). A read under that by more than SkewTol is a wrong clock (skew): the estimate.
    public static float BlastLeft(bool readOk, bool running, float read, float anticipation, float since, float litWithin, out bool usedRead, out bool skew)
    {
        float left = BlastLeft(readOk, running, read, anticipation, since, out usedRead);
        skew = false;
        if (usedRead && litWithin >= 0f && litWithin <= FreshGap && read < anticipation - since - litWithin - SkewTol)
        {
            skew = true; usedRead = false;
            left = Estimate(anticipation, since);
        }
        return left;
    }

    // The left time the cluster's end is counted from (the dodge's breakdown guard): never before the estimate — a short
    // read must not end the dodge before the blast (13판 L8: the guard came at +2.0 s, the blast at +2.46 s).
    public static float EndLeft(float left, float anticipation, float since) => Math.Max(left, Estimate(anticipation, since));

    // When the cluster's last blast is expected, seconds after the reading: left + one chain link per hop + the 0.6 s
    // from a wall gone to its damage.
    public static float ExpectedAfter(float left, int hops) => left + ChainLink * hops + SettleAfterAll;

    // G2: a closed wall seen lit again opens again only when it is another entity (hit anew) or state 0 was seen there.
    public static bool Reopens(bool sameEntity, bool sawZeroSince) => !sameEntity || sawZeroSince;

    // 검수 반영 1 (detonate2-impl-1-review 고치면 좋음 1): every lit cluster closes at last — at the anticipation + one chain link
    // per hop + T_wait from first sight (natural, no chain: 2.5 + 4.2 = 6.7 s), whatever the timer says (a wall that stays lit
    // without going off would otherwise keep the move filter and the brain wait for ever)
    public static float WatchCap(float anticipation, int hops, float tWait) => anticipation + ChainLink * hops + tWait;

    // R4: a quiet end waits while the lit wall's own timer still runs with time left.
    public static End WatchEnd(int total, int gone, float sinceFirstSeen, float lastGoneAt, float tWait, bool timerRunning, float timerLeft)
    {
        var e = EndState(total, gone, 0f, lastGoneAt, sinceFirstSeen, tWait);   // times from first seen (lastGoneAt: the last wall gone, 0 none)
        if (e == End.Quiet && timerRunning && timerLeft > 0f) return End.Running;
        return e;
    }

    static readonly (int x, int y)[] Four ={ (1, 0), (-1, 0), (0, 1), (0, -1) };
    static readonly (int x, int y)[] Eight = { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };

    // Breadth-first walk over walkable cells (4-neighbours) from `from` to the first cell `goal` accepts, at most
    // maxSteps cells long. The path holds the cells after `from` (empty when `from` itself is a goal); null: none.
    public static List<(int x, int y)> Bfs((int x, int y) from, Func<(int x, int y), bool> walkable, Func<(int x, int y), bool> goal, int maxSteps)
    {
        if (goal(from)) return new List<(int x, int y)>();
        var prev = new Dictionary<(int x, int y), (int x, int y)>();
        var depth = new Dictionary<(int x, int y), int> { [from] = 0 };
        var q = new Queue<(int x, int y)>(); q.Enqueue(from);
        while (q.Count > 0)
        {
            var c = q.Dequeue();
            if (depth[c] >= maxSteps) continue;
            foreach (var d in Four)
            {
                var n = (c.x + d.x, c.y + d.y);
                if (depth.ContainsKey(n) || !walkable(n)) continue;
                depth[n] = depth[c] + 1; prev[n] = c;
                if (goal(n))
                {
                    var path = new List<(int x, int y)>();
                    for (var k = n; !k.Equals(from); k = prev[k]) path.Add(k);
                    path.Reverse();
                    return path;
                }
                q.Enqueue(n);
            }
        }
        return null;
    }

    // Where to stand for the hit: a walkable 4-neighbour of e that the AI reaches (reach != null: the walk-only plan
    // gave a way), the one whose own retreat is shortest, then nearest to the AI. Returns false when none.
    public static bool PickStand((int x, int y) e, Func<(int x, int y), bool> standOk, Func<(int x, int y), bool> reachable,
        Func<(int x, int y), List<(int x, int y)>> retreatFrom, float aiX, float aiY, out (int x, int y) stand, out List<(int x, int y)> retreat)
    {
        stand = default; retreat = null;
        int bestLen = int.MaxValue; float bestD = float.MaxValue; bool ok = false;
        foreach (var d in Four)
        {
            var n = (e.x + d.x, e.y + d.y);
            if (!standOk(n) || !reachable(n)) continue;
            var r = retreatFrom(n);
            if (r == null) continue;
            float da = Dist(aiX, aiY, n);
            if (r.Count < bestLen || r.Count == bestLen && da < bestD) { bestLen = r.Count; bestD = da; stand = n; retreat = r; ok = true; }
        }
        return ok;
    }

    // The way back from the stand (2-1-4): walk-only cells, ending on the first cell at least dSafe from every cluster
    // wall, no longer than maxTiles, never into another cluster's linked reach (avoid). Null: no such way.
    public static List<(int x, int y)> PickRetreat((int x, int y) stand, Func<(int x, int y), bool> walkable, IList<(int x, int y)> cluster,
        float dSafe, float maxTiles, Func<(int x, int y), bool> avoid)
    {
        int steps = (int)Math.Floor(maxTiles);
        return Bfs(stand, c => walkable(c) && (avoid == null || !avoid(c)), c => MinDist(c.x, c.y, cluster) >= dSafe, steps);
    }

    // The greedy step when the way is blocked (2-2-4): the walkable 8-neighbour of here that is farthest from the cluster,
    // only when it is farther than here; false: no better cell.
    public static bool GreedyStep((int x, int y) here, Func<(int x, int y), bool> walkable, IList<(int x, int y)> cluster, out (int x, int y) next)
    {
        next = here; float best = MinDist(here.x, here.y, cluster); bool ok = false;
        foreach (var d in Eight)
        {
            var n = (here.x + d.x, here.y + d.y);
            if (!walkable(n)) continue;
            if (d.x != 0 && d.y != 0 && !(walkable((here.x + d.x, here.y)) && walkable((here.x, here.y + d.y)))) continue;   // no corner cut
            float md = MinDist(n.Item1, n.Item2, cluster);
            if (md > best + 1e-3f) { best = md; next = n; ok = true; }
        }
        return ok;
    }

    // 2차 C5 (F4): the cluster's key — the first of its cells sorted by x then y ("cluster:x,y"), the same whichever wall is E
    public static string ClusterKey(IList<(int x, int y)> cells)
    {
        if (cells == null || cells.Count == 0) return "cluster:";
        var b = cells[0];
        foreach (var c in cells) if (c.x < b.x || c.x == b.x && c.y < b.y) b = c;
        return $"cluster:{b.x},{b.y}";
    }

    // 검수 반영 2 (C4): a way round explosive walls is offered only when at most AvoidExtraTiles (the lighting's extra cost)
    // longer than the plain way through them
    public const int AvoidExtraTiles = 20;
    public static bool AvoidWayOk(int roundTiles, int plainTiles) => roundTiles <= plainTiles + AvoidExtraTiles;

    // Formats a signed route-length delta for detour logs (+4, -6, 0).
    public static string FormatDelta(int diff) => diff.ToString("+#;-#;0", System.Globalization.CultureInfo.InvariantCulture);

    public const string ExplosiveMidStopText = "진행 중 다음 구간이 폭발성 벽을 지나 멈춤(이 선택지는 폭발성 벽을 지나지 않는 길로 낸 것). 다른 길·다른 행동을 선택.";
    public static string ExplosiveStopFor(int stepsTaken) => stepsTaken > 0 ? ExplosiveMidStopText : AIExploreJudge.ExplosiveStopText;
    public static bool IsExplosiveStop(string reason) => !string.IsNullOrEmpty(reason) && (reason.Contains(AIExploreJudge.ExplosiveStopText) || reason.Contains(ExplosiveMidStopText));

    // Pre-checks whether the explosive wall on a planned route is fully observable and has a reachable stand with a valid retreat.
    public static bool ScriptRowPrecheck(
        bool inView,
        bool firstWallIsExplosive,
        bool hasStandNeighbor,
        bool hasRetreat,
        bool clusterOutOfView,
        bool perimeterInView,
        out string why)
    {
        if (!inView) { why = "폭발 벽이 시야 밖"; return false; }
        if (!firstWallIsExplosive) { why = "폭발 벽 앞에 먼저 부술 벽이 있음"; return false; }
        if (clusterOutOfView) { why = "폭발 벽 무리 연결 범위 일부가 시야 밖"; return false; }
        if (!perimeterInView) { why = "기지 판정 범위(무리 둘레) 일부가 시야 밖"; return false; }
        if (!hasStandNeighbor) { why = "폭발 벽 옆에 설 수 있는 칸이 없음"; return false; }
        if (!hasRetreat) { why = "치는 자리에서 물러날 자리가 없음"; return false; }
        why = "";
        return true;
    }

    // 반영 2 R-a (detonate2-impl-1-review 반영 확인): a failed skill end is the blast move filter's (counted as cancelled
    // by the gather script) only when the filter cut a step within BlastHeldSeconds before the end — not for a cut long
    // before (a tool-short end later is a real failure) — and never for the script's own DetonateSkill (its refused judge
    // must reach NoteEnd as a failure to leave the cluster out 60 s)
    public const float BlastHeldSeconds = 3f;
    public static bool HeldByBlast(int status, string key, float blockAt, float now)
        => status == 1 && !(key ?? "").StartsWith("detonate:", StringComparison.Ordinal) && blockAt >= 0f && now >= blockAt && now - blockAt <= BlastHeldSeconds;

    // ---- 2차 C5: the switch of the gather script's lighting (off wins, then on, else the default)
    public static bool AutoOn(bool defaultOn, bool onFile, bool offFile) => !offFile && (onFile || defaultOn);

    // ---- 2차 C3: the dodge (detonate2-design 2절)
    public const float DodgeReact = 0.3f;        // 2-3: the time to turn and start (with StartDelay 0.4) taken off the left time
    public const float DodgeLimitMin = 2.0f, DodgeLimitPad = 0.5f;   // F2: the breakdown guard
    public const float DodgeRestartGap = 0.3f; public const int DodgeRestartMax = 3;   // F2: restarts per cluster

    // 2-3: the walking budget in tiles from the time left: 4.0 × max(0, left − 0.4 − 0.3)
    public static float DodgeBudget(float left) => Speed * Math.Max(0f, left - StartDelay - DodgeReact);
    // F2: the guard = the latest expected end of the clusters dodged − the start + 0.5, at least 2.0 s
    public static float DodgeLimit(float latestEndAfterStart) => Math.Max(DodgeLimitMin, latestEndAfterStart + DodgeLimitPad);

    // 2-1: why a body within a lit cluster's safe distance starts no dodge, in this order ("" = it starts)
    public static string DodgeSkip(bool off, bool down, bool ownRetreat, bool locked)
        => off ? "off" : down ? "down" : ownRetreat ? "own-retreat" : locked ? "locked" : "";

    // F2: a start for a cluster: the first one, or again when the last ended over 0.3 s ago and fewer than 3 restarts
    public enum DodgeGo { Start, Wait, GiveUp }
    public static DodgeGo DodgeAgain(int starts, float sinceLastStart)
    {
        if (starts == 0) return DodgeGo.Start;
        if (starts - 1 >= DodgeRestartMax) return DodgeGo.GiveUp;
        return sinceLastStart >= DodgeRestartGap ? DodgeGo.Start : DodgeGo.Wait;
    }

    // A group of walls with its own safe distance (one lit cluster). Margin: how far beyond every group's safe distance
    // (x, y) stands (negative: inside one); +inf with no group.
    public struct Group { public IList<(int x, int y)> Cells; public float DSafe; }
    public static float GroupMargin(float x, float y, IList<Group> groups)
    {
        float m = float.PositiveInfinity;
        if (groups != null) foreach (var g in groups) { float d = MinDist(x, y, g.Cells) - g.DSafe; if (d < m) m = d; }
        return m;
    }

    // 2-3: the way out of every group (walk-only cells, at most maxTiles, never into avoid). G8: among ways of the same
    // length the one whose cells keep farthest from the lit walls wins (each cell keeps the predecessor whose way's
    // smallest margin is largest; among the goal cells of the first layer that has one, the largest such margin).
    public static List<(int x, int y)> PickDodge((int x, int y) from, Func<(int x, int y), bool> walkable, IList<Group> groups, float maxTiles, Func<(int x, int y), bool> avoid)
    {
        if (GroupMargin(from.x, from.y, groups) >= 0f) return new List<(int x, int y)>();
        int steps = (int)Math.Floor(maxTiles);
        if (steps <= 0) return null;
        var prev = new Dictionary<(int x, int y), (int x, int y)>();
        var score = new Dictionary<(int x, int y), float> { [from] = GroupMargin(from.x, from.y, groups) };
        var layer = new List<(int x, int y)> { from };
        for (int depth = 1; depth <= steps && layer.Count > 0; depth++)
        {
            var next = new List<(int x, int y)>();
            foreach (var c in layer)
                foreach (var d in Four)
                {
                    var n = (c.x + d.x, c.y + d.y);
                    if (!walkable(n) || avoid != null && avoid(n)) continue;
                    float cand = Math.Min(score[c], GroupMargin(n.Item1, n.Item2, groups));
                    if (score.TryGetValue(n, out float old))
                    {
                        if (!next.Contains(n) || cand <= old + 1e-5f) continue;   // only a cell of this layer may change its way
                    }
                    else next.Add(n);
                    score[n] = cand; prev[n] = c;
                }
            (int x, int y) best = default; bool found = false; float bs = float.NegativeInfinity;
            foreach (var n in next)
                if (GroupMargin(n.Item1, n.Item2, groups) >= 0f && score[n] > bs) { bs = score[n]; best = n; found = true; }
            if (found)
            {
                var path = new List<(int x, int y)>();
                for (var k = best; !k.Equals(from); k = prev[k]) path.Add(k);
                path.Reverse();
                return path;
            }
            layer = next;
        }
        return null;
    }

    // fix13 (2-6, 사용자 지시 '못 빠져도 최대한 멀어지게'): when no way gets out of every group in time, the way to the
    // reachable cell farthest out (largest margin) within maxSteps 4-neighbour steps, whose cells never come more than
    // `slack` closer than here (it does not walk past the lit walls to get out). Ties: the shorter way, then the way that
    // keeps farther (G8). null: no cell better than here by more than 0.1. The steps: FarSteps.
    public const int FarMinSteps = 3;
    public const float FarSlack = 0.25f;
    public static int FarSteps(float left) => Math.Min(ScanRadius, Math.Max(FarMinSteps, (int)Math.Floor(Speed * Math.Max(0f, left))));
    public static List<(int x, int y)> PickDodgeFarthest((int x, int y) from, Func<(int x, int y), bool> walkable, IList<Group> groups, int maxSteps, Func<(int x, int y), bool> avoid, float slack = FarSlack)
    {
        float here = GroupMargin(from.x, from.y, groups);
        if (float.IsPositiveInfinity(here) || maxSteps <= 0) return null;
        float floor = here - slack;
        var prev = new Dictionary<(int x, int y), (int x, int y)>();
        var score = new Dictionary<(int x, int y), float> { [from] = here };
        var depthOf = new Dictionary<(int x, int y), int> { [from] = 0 };
        var layer = new List<(int x, int y)> { from };
        (int x, int y) best = from; float bestM = here + 0.1f; bool found = false;
        for (int depth = 1; depth <= maxSteps && layer.Count > 0; depth++)
        {
            var next = new List<(int x, int y)>();
            foreach (var c in layer)
                foreach (var d in Four)
                {
                    var n = (c.x + d.x, c.y + d.y);
                    if (!walkable(n) || avoid != null && avoid(n)) continue;
                    float m = GroupMargin(n.Item1, n.Item2, groups);
                    if (m < floor) continue;
                    float cand = Math.Min(score[c], m);
                    if (depthOf.TryGetValue(n, out int dn))
                    {
                        if (dn != depth || cand <= score[n] + 1e-5f) continue;
                    }
                    else { next.Add(n); depthOf[n] = depth; }
                    score[n] = cand; prev[n] = c;
                }
            foreach (var n in next)
            {
                float m = GroupMargin(n.Item1, n.Item2, groups);
                if (m > bestM + 1e-4f || found && Math.Abs(m - bestM) <= 1e-4f && depthOf[n] == depthOf[best] && score[n] > score[best]) { bestM = m; best = n; found = true; }
            }
            layer = next;
        }
        if (!found) return null;
        var path = new List<(int x, int y)>();
        for (var k = best; !k.Equals(from); k = prev[k]) path.Add(k);
        path.Reverse();
        return path;
    }

    // 2-4 (검수 반영 4): a lit cluster that overflows the watch's read square goes on past its edge: the side it overflows
    // to (from the lit wall toward its members on the edge) is no way out. Unit direction (0,0 when none overflow).
    public static (float x, float y) OverflowDir((int x, int y) lit, IList<(int x, int y)> cells, int scan)
    {
        float sx = 0f, sy = 0f; int n = 0;
        foreach (var c in cells) if (Math.Max(Math.Abs(c.x - lit.x), Math.Abs(c.y - lit.y)) >= scan) { sx += c.x - lit.x; sy += c.y - lit.y; n++; }
        float len = (float)Math.Sqrt(sx * sx + sy * sy);
        return n == 0 || len < 1e-4f ? (0f, 0f) : (sx / len, sy / len);
    }
    // a cell is toward an overflow side from here (its step has a positive part along that direction)
    public static bool TowardOverflow((int x, int y) here, (int x, int y) c, (float x, float y) dir) => (c.x - here.x) * dir.x + (c.y - here.y) * dir.y > 1e-4f;

    // 2-3: the greedy step against every group: the walkable 8-neighbour with the largest margin, only when larger than here
    public static bool GreedyDodge((int x, int y) here, Func<(int x, int y), bool> walkable, IList<Group> groups, out (int x, int y) next)
    {
        next = here; float best = GroupMargin(here.x, here.y, groups); bool ok = false;
        foreach (var d in Eight)
        {
            var n = (here.x + d.x, here.y + d.y);
            if (!walkable(n)) continue;
            if (d.x != 0 && d.y != 0 && !(walkable((here.x + d.x, here.y)) && walkable((here.x, here.y + d.y)))) continue;
            float m = GroupMargin(n.Item1, n.Item2, groups);
            if (m > best + 1e-3f) { best = m; next = n; ok = true; }
        }
        return ok;
    }

    // 2-2: the move filter against the lit clusters: a step that brings the body closer to a wall of a group within that
    // group's safe distance is cut
    public static bool BlocksMove(float x, float y, float dx, float dy, IList<Group> groups, float step)
    {
        if (groups == null) return false;
        foreach (var g in groups) if (BlocksMove(x, y, dx, dy, g.Cells, g.DSafe, step)) return true;
        return false;
    }

    // 2-5 (F3, G9, R7): after the dodge, the brain neither applies a script pick nor starts a call while a cluster this
    // character dodged, or its own blast zone, is open and it is out of combat. The wait ends at the close, the combat
    // mode, the self-defence episode (R7: a hit from something unseen), or a down. "" = no wait, else why it ended.
    public static string BrainWaitEnd(bool areaOpen, bool combat, bool selfDefence, bool down)
        => !areaOpen ? "closed" : combat ? "combat" : selfDefence ? "self-defence" : down ? "down" : "";

    // ---- the judge (2-1). Every fact the mod reads; the first refusal wins (its sentence is the reason).
    public sealed class Person { public string Name = ""; public bool Read; public float Dist = -1f; public float Approach; public bool HasHistory; }
    public sealed class Facts
    {
        public bool Explosive, IgnoreExploding;
        public int ClusterCount; public bool ClusterOverflow;
        public bool StandFound, RetreatFound; public int RetreatTiles;
        public readonly List<Person> People = new List<Person>();
        public bool CheckApproach;          // at the stand (history exists); the command time has none
        public float BaseNearest = -1f;     // nearest placed object / base cell to any cluster wall (-1 none)
        public string BaseWhat = "";
        // 레일 보호 (조각 R, design-s4.md 14.3 2번): the nearest rail cell (any layer) within reach + 1 of the cluster
        // (-1 none) — refused like the base, wherever it is (no base range, no switch)
        public float RailNearest = -1f;
        public int RailX, RailY;
        public bool BaseOutOfView;          // F4: a cell of the base check (reach + 1 round the cluster) is out of the AI's view
        public float EnemyNearest = -1f;    // nearest enemy in view to the AI, the stand, the way or the safe tile (-1 none)
        public bool InCombat;
        public float HpFrac = 1f;
        // the best carried mining tool (ToolId, ToolVariation), its estimated gross hit, and this wall (WallId) with its
        // DamageReductionCD; ToolHit: the net damage of one hit (AIHandCapabilities.NetHit)
        public bool ToolFound; public string ToolId = ""; public int ToolVariation; public int ToolGross; public string WallId = "";
        public int WallReduction, WallMaxPerHit, WallMinPerHit; public int WallHp = -1;
        public int ToolHit => AIHandCapabilities.NetHit(ToolGross, WallReduction, WallMaxPerHit, WallMinPerHit);
        public float Radius = DefaultRadius;
    }

    // 레일 보호 검수 H1: an explosive wall that is MINED (MineSkill: a mine choice, a dig's tunnel child) blows up as a
    // detonation does, with the hand that mines it (a pickaxe passes the body's swing check). The same reach as the judge's
    // rail line: any rail cell within R_link + 1 of a wall of its cluster. `at` / `dist` = the nearest one.
    public static bool RailInReach(List<(int x, int y)> cluster, float radius, Func<(int x, int y), bool> isRail, out (int x, int y) at, out float dist)
    {
        at = default; dist = -1f;
        if (cluster == null || isRail == null) return false;
        float lim = RLink(radius) + 1f;
        int br = (int)Math.Ceiling(lim);
        var rail = new Dictionary<(int x, int y), bool>();   // each cell read once
        foreach (var c in cluster)
            for (int dx = -br; dx <= br; dx++)
                for (int dy = -br; dy <= br; dy++)
                {
                    var t = (c.x + dx, c.y + dy);
                    float d = Dist(c, t);
                    if (d > lim) continue;
                    if (!rail.TryGetValue(t, out bool r)) rail[t] = r = isRail(t);
                    if (r && (dist < 0f || d < dist)) { dist = d; at = t; }
                }
        return dist >= 0f;
    }
    public static string MineRailText((int x, int y) wall, (int x, int y) at, float dist, float radius)
        => AIRail.Refuse($"폭발 벽 ({wall.x},{wall.y})을 캐면 터지는데 레일 ({at.x},{at.y})이 무리에서 {AIFmt.F(dist, 1)}칸(한도 {AIFmt.F(RLink(radius) + 1f, 2)}칸) — 캐지 않음");
    public static string MineRailShape => AIRail.Refuse("폭발 벽 (#,#)을 캐면 터지는데 레일 (#,#)이 무리에서 #칸(한도 #칸) — 캐지 않음");

    public static bool Judge(Facts f, out string why)
    {
        float rl = RLink(f.Radius);
        why = "";
        if (!f.Explosive) { why = "대상 칸이 폭발성 벽이 아님"; return false; }
        if (f.IgnoreExploding) { why = "이 벽은 게임 자료상 폭발하지 않음(ignoreExploding)"; return false; }
        if (f.ClusterOverflow) { why = $"함께 터질 수 있는 폭발성 벽 무리가 읽은 범위({ScanRadius}칸) 밖까지 이어짐"; return false; }
        if (!f.StandFound) { why = "걷기만으로 갈 수 있는 대상 옆 칸이 없음"; return false; }
        if (!f.RetreatFound) { why = $"치는 자리에서 걷기 {MaxRetreatTiles:F1}칸 안에 무리 모든 벽에서 {DSafe(f.Radius):F2}칸 떨어진 물러날 자리가 없음"; return false; }
        // 사용자 결정 2026-11-13 ("플레이어 보호는 꺼", "차라리 ai 보호도 끄고"): nobody near the cluster refuses the hit —
        // people get the chat warning and step away themselves, other AI characters back off by the dodge (2절). The people
        // are still read (the judge line shows them). PeopleProtect is the one place that would bring the 1차 refusals back.
        if (PeopleProtect && f.People.Count == 0) { why = "다른 플레이어 위치를 하나도 못 읽음(호스트가 없을 리 없음)"; return false; }
        if (PeopleProtect) foreach (var p in f.People)
        {
            if (!p.Read) { why = $"{p.Name} 위치를 읽지 못함"; return false; }
            if (p.Dist <= PeopleNear) { why = $"{p.Name}이(가) 무리에서 {p.Dist:F1}칸(한도 {PeopleNear:F0}칸)"; return false; }
            if (f.CheckApproach && p.HasHistory && p.Dist <= PeopleApproachRange && p.Approach >= PeopleApproachDelta)
            { why = $"{p.Name}이(가) {p.Dist:F1}칸에서 무리 쪽으로 다가오는 중(1초에 {p.Approach:F1}칸)"; return false; }
        }
        if (f.BaseOutOfView) { why = "기지 판정 범위(무리 둘레) 일부가 시야 밖"; return false; }
        if (f.RailNearest >= 0f && f.RailNearest <= rl + 1f) { why = AIRail.Refuse($"레일 ({f.RailX},{f.RailY})이 무리에서 {AIFmt.F(f.RailNearest, 1)}칸(한도 {AIFmt.F(rl + 1f, 2)}칸)"); return false; }
        if (f.BaseNearest >= 0f && f.BaseNearest <= rl + 1f) { why = $"놓은 물건·기지({f.BaseWhat})가 무리에서 {f.BaseNearest:F1}칸(한도 {rl + 1f:F2}칸)"; return false; }
        if (f.InCombat) { why = "전투 중"; return false; }
        if (f.EnemyNearest >= 0f && f.EnemyNearest <= EnemyNear) { why = $"적이 {f.EnemyNearest:F1}칸(한도 {EnemyNear:F0}칸)"; return false; }
        if (f.HpFrac < HpMin) { why = $"체력 {f.HpFrac * 100:F0}%(최소 {HpMin * 100:F0}%)"; return false; }
        string tw = ToolWhy(f.ToolFound, f.ToolId, f.ToolVariation, f.WallId, f.ToolGross, f.WallReduction, f.WallMaxPerHit, f.WallMinPerHit, f.WallHp);
        if (tw != null) { why = tw; return false; }
        return true;
    }

    // The tool conditions of a hit (the judge and the gather script's row both use them): a carried mining tool, its net hit
    // (gross through the wall's DamageReductionCD: AIHandCapabilities.NetHit) lowers the wall, one hit does not break it, and
    // this tool (id and variation) did not fail to light this wall earlier in the run (Unlit). null: all hold.
    public static string ToolWhy(bool found, string toolId, int variation, string wallId, int gross, int red, int maxPerHit, int minPerHit, int hp)
    {
        if (!found) return "가진 캐는 도구가 없음";
        int net = AIHandCapabilities.NetHit(gross, red, maxPerHit, minPerHit);
        if (net <= 0) return $"가진 캐는 도구 가운데 가장 나은 {toolId}(으)로도 이 벽이 줄지 않음(추정 한 번 피해 {gross} ≤ 감소 {red})";
        if (hp >= 0 && net >= hp) return $"한 번에 부서질 수 있음(추정 한 번 피해 {net} ≥ 벽 체력 {hp})";
        if (Unlit(toolId, variation, wallId)) return UnlitText(toolId, variation, wallId);
        return null;
    }

    // The fuse after the swing: lit once the tile shows its first damage (FirstDamage); no damage FirstDamageWait seconds after
    // the swing: not lit.
    public const float FirstDamageWait = 0.5f;
    public enum Fuse { Waiting, Lit, Unlit }
    public static Fuse FuseState(int first, int now, int maxHp, float sinceSwing)
        => FirstDamage(first, now, maxHp) ? Fuse.Lit : sinceSwing >= FirstDamageWait ? Fuse.Unlit : Fuse.Waiting;

    // The (tool id, variation, wall id) hits that did not light in this world in this run, kept in memory only (not saved).
    private static readonly HashSet<(string tool, int variation, string wall)> _unlit = new HashSet<(string, int, string)>();
    private static string _unlitWorld;
    // another world: the remembered hits go
    public static void UnlitWorld(string world) { if (world != _unlitWorld) { _unlit.Clear(); _unlitWorld = world; } }
    public static void NoteUnlit(string toolId, int variation, string wallId) => _unlit.Add((toolId ?? "", variation, wallId ?? ""));
    public static bool Unlit(string toolId, int variation, string wallId) => _unlit.Contains((toolId ?? "", variation, wallId ?? ""));
    public static string UnlitText(string toolId, int variation, string wallId)
        => $"{toolId}(변형 {variation})(으)로 {wallId}을(를) 쳤을 때 이번 실행에서 불이 안 붙었음(첫 휘두름 뒤 {AIFmt.F(FirstDamageWait, 1)}초 안에 피해 없음)";

    // 폭발 벽 2차 C1 (detonate2-design 4-2): an object in the blast judge's reach is one people placed when any of these
    // holds: a container / inventory (chests), a recipe list (stations), a door or gate, an id someone can make (hand or
    // station recipe), a crop on tilled ground. Only a critter is out first (people, enemies and pick-ups never reach
    // this). A natural mark (root, destructible) counts only when none of the five holds: any of them wins (refusal).
    public static bool PlacedByPeople(bool hasInv, bool canCraft, bool door, bool craftable, bool crop, bool naturalMark, bool critter)
    {
        if (critter) return false;
        if (hasInv || canCraft || door || craftable || crop) return true;
        return false;   // naturalMark or nothing known: nature (an uncraftable thing someone carried here is missed: 4-2 남는 위험)
    }

    // M3: the first damage on the tile: no tile entity before the first hit (-1) and a value below the wall's full health after it
    // (maxHp 0 or less: not known — any value); or a lower value than before.
    public static bool FirstDamage(int first, int now, int maxHp) => first < 0 ? now >= 0 && (maxHp <= 0 || now < maxHp) : now >= 0 && now < first;

    // M6: the zone's end. All walls gone: done SettleAfterAll after the last one. Otherwise quiet: no new wall gone for
    // tWait since the last one went (or since the first swing when none went).
    public enum End { Running, AllGone, Quiet }
    public static End EndState(int total, int gone, float firstSwingAt, float lastGoneAt, float now, float tWait)
    {
        if (gone >= total && total > 0) return now - lastGoneAt >= SettleAfterAll ? End.AllGone : End.Running;
        float since = gone > 0 ? lastGoneAt : firstSwingAt;
        return now - since >= tWait ? End.Quiet : End.Running;
    }

    public const float DodgeExitPad = 0.6f;     // extra clearance beyond DSafe aimed by DodgeSkill before ending
    public const float FilterMinStep = 0.5f;    // minimum predicted lookahead for FilterMove (exceeds one 20 Hz server tick)

    // Blocks a move (dx, dy) from (x, y) if the closest point on the predicted segment [0, step] enters dSafe while moving closer.
    public static bool BlocksMove(float x, float y, float dx, float dy, IList<(int x, int y)> remaining, float dSafe, float step = 0.1f)
    {
        float len = (float)Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f || remaining == null || remaining.Count == 0) return false;
        float ux = dx / len, uy = dy / len;
        foreach (var w in remaining)
        {
            float rx = w.x - x, ry = w.y - y;
            float proj = rx * ux + ry * uy;
            if (proj <= 1e-5f) continue;
            float t = proj < step ? proj : step;
            float cx = x + ux * t, cy = y + uy * t;
            float d0 = Dist(x, y, w), dMin = Dist(cx, cy, w);
            if (dMin < dSafe && dMin < d0 - 1e-5f) return true;
        }
        return false;
    }
}
