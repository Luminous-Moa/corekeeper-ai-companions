using System;
using System.Collections.Generic;

// Ordering, reach/fence filtering, refusal memory, and formatting rules for layer-2b frontier dig-out choices.
// Destination steps prioritize ends nearest the destination; exploration prioritizes highest novelty, breaking ties by lower cost.
public static class MoveBlindRules
{
    public static List<int> Order(IList<(int x, int y, int novelty, int cost)> ends, bool hasDest, float dx, float dy)
    {
        var idx = new List<int>(); for (int i = 0; i < ends.Count; i++) idx.Add(i);
        float D(int i) => (float)Math.Sqrt((ends[i].x - dx) * (ends[i].x - dx) + (ends[i].y - dy) * (ends[i].y - dy));
        idx.Sort((a, b) =>
        {
            int c = hasDest ? D(a).CompareTo(D(b)) : ends[b].novelty.CompareTo(ends[a].novelty);
            if (c == 0) c = ends[a].cost.CompareTo(ends[b].cost);
            return c != 0 ? c : a.CompareTo(b);
        });
        return idx;
    }
    // 검수 1 K1 (HEAD 결정): before any route plan (DigOutPlanTries a build) the ends no way within the limits can reach are left
    // out — the way steps four neighbours (AITunnel), so its tiles are at least the Manhattan distance body → end, and a way
    // offered has at most DigBlindMaxWalkTiles + DigBlindMaxWalls tiles; the ends within ClusterTiles of one avoided (refused by
    // the limits or failed lately: the build's memory, AIBrain.DigOutSteps) are left out too, so the plans do not go to one heap
    // of neighbouring ends. Then Order. The build also skips, within a build, the ends near one it just tried (NearAny).
    public const int ClusterTiles = 6;
    public const int UnlimitedWallsMaxManhattan = 120;
    public const float RefusedSeconds = 60f, FailedSeconds = WayMemoryParams.DefaultBlindNearSeconds;
    public static bool Reachable(int mx, int my, int ex, int ey, MoveRunParams P, int fillAvail = 0)
    {
        if (P.DigBlindUnlimitedWalls) return Math.Abs(ex - mx) + Math.Abs(ey - my) <= UnlimitedWallsMaxManhattan;
        int maxWalls = Math.Max(0, P.DigBlindMaxWalls);
        int maxWalk = Math.Max(0, P.DigBlindMaxWalkTiles);
        int maxFills = Math.Min(Math.Max(0, P.DigBlindMaxFills), Math.Max(0, fillAvail));
        return Math.Abs(ex - mx) + Math.Abs(ey - my) <= maxWalk + maxWalls + maxFills;
    }
    public static bool NearAny(int x, int y, IList<(int x, int y)> pts)
    {
        if (pts != null) foreach (var q in pts) if (Math.Max(Math.Abs(q.x - x), Math.Abs(q.y - y)) <= ClusterTiles) return true;
        return false;
    }
    // 재검수 K2 (HEAD 결정): an avoided point carries how far it covers — an end refused by the walls / walked tiles limits covers
    // itself only (0: a neighbour nearer the body has fewer walls and steps as often as not), one with no way, through the base's
    // own edge, through a wall someone else made, or failed lately covers its neighbours within ClusterTiles (they are likely the same)
    public static int RefuseRadius(bool heap) => heap ? ClusterTiles : 0;
    public static bool Covered(int x, int y, IList<(int x, int y, int r)> pts)
    {
        if (pts != null) foreach (var q in pts) if (Math.Max(Math.Abs(q.x - x), Math.Abs(q.y - y)) <= q.r) return true;
        return false;
    }
    // Euclidean circle check for active fled-spot zones.
    public static bool FledCovered(int x, int y, IList<(float x, float y, float r)> fledZones)
    {
        if (fledZones != null)
        {
            for (int i = 0; i < fledZones.Count; i++)
            {
                var q = fledZones[i];
                float dx = x - q.x, dy = y - q.y;
                if (dx * dx + dy * dy <= q.r * q.r) return true;
            }
        }
        return false;
    }
    // Avoid-zone filter for frontier ends: outside effR excludes ends within effR;
    // inside effR excludes ends that do not move strictly outward or cut deeper through the zone.
    public static bool AvoidZoneBlocked(float meX, float meY, int endX, int endY, IList<(float x, float y, float r)> avoidZones)
    {
        if (avoidZones == null || avoidZones.Count == 0) return false;
        for (int i = 0; i < avoidZones.Count; i++)
        {
            var z = avoidZones[i];
            float dMe = (float)Math.Sqrt((meX - z.x) * (meX - z.x) + (meY - z.y) * (meY - z.y));
            float dEnd = (float)Math.Sqrt((endX - z.x) * (endX - z.x) + (endY - z.y) * (endY - z.y));
            if (dMe <= z.r)
            {
                if (dEnd <= dMe) return true;
                if (dMe > 1f)
                {
                    float dx = endX - meX, dy = endY - meY, l = dx * dx + dy * dy;
                    float t = l < 1e-6f ? 0f : Math.Max(0f, Math.Min(1f, ((z.x - meX) * dx + (z.y - meY) * dy) / l));
                    float sx = meX + t * dx - z.x, sy = meY + t * dy - z.y;
                    if (Math.Sqrt(sx * sx + sy * sy) < dMe - 1f) return true;
                }
                continue;
            }
            if (dEnd <= z.r) return true;
        }
        return false;
    }
    public static List<int> Pick(IList<(int x, int y, int novelty, int cost)> ends, int mx, int my, bool hasDest, float dx, float dy, MoveRunParams P, IList<(int x, int y)> avoid, int fillAvail = 0)
        => Pick(ends, mx, my, hasDest, dx, dy, P, avoid == null ? null : new List<(int x, int y)>(avoid).ConvertAll(a => (a.x, a.y, ClusterTiles)), -1f, fillAvail);
    // 호스트문채집 검수 1 M2 (HEAD 결정 (가): a dest step digs behind the body only within the fence): the fence of a dest step — the
    // farthest a chosen target may lie from the destination, the rules' own (MoveRunState.Fenced: past the nearest + DriftTiles
    // and past the body now is not picked); -1: no fence (DriftTiles off, no nearest yet). The build leaves the ends past it out of
    // both orders (Pick and NearOrder), so no route plan goes to an end the rules would not pick
    public static float FenceLine(float nearLine, float lineNow, MoveRunParams P) => P.DriftTiles <= 0f || nearLine < 0f ? -1f : Math.Max(nearLine + P.DriftTiles, lineNow);
    public static bool InFence(int x, int y, bool hasDest, float dx, float dy, float fence)
        => !hasDest || fence < 0f || Math.Sqrt((x - dx) * (x - dx) + (y - dy) * (y - dy)) <= fence;
    // (호스트문채집 검수 2 L2: only the ends in reach — one past the reach bound would not be planned without the fence either)
    public static int FencedOut(IList<(int x, int y, int novelty, int cost)> ends, int mx, int my, MoveRunParams P, bool hasDest, float dx, float dy, float fence, int fillAvail = 0)
    {
        int n = 0;
        for (int i = 0; i < ends.Count; i++) if (Reachable(mx, my, ends[i].x, ends[i].y, P, fillAvail) && !InFence(ends[i].x, ends[i].y, hasDest, dx, dy, fence)) n++;
        return n;
    }
    // Removes expired refusals only after a full round closes; returns how many entries were removed.
    public static int ForgetRefused(List<(int x, int y, float until, int r, BlindRejectKind kind)> mem, float now, bool roundDone)
        => mem == null || !roundDone ? 0 : mem.RemoveAll(a => a.until <= now);

    // Looks up the remembered rejection kind covering (x, y) from the build's refusal memory.
    public static bool TryAvoidRejectKind(int x, int y, IList<(int x, int y, float until, int r, BlindRejectKind kind)> mem, out BlindRejectKind kind)
    {
        if (mem != null)
        {
            for (int i = 0; i < mem.Count; i++)
            {
                var a = mem[i];
                if (Math.Max(Math.Abs(a.x - x), Math.Abs(a.y - y)) <= a.r)
                {
                    kind = a.kind;
                    return kind != BlindRejectKind.None;
                }
            }
        }
        kind = BlindRejectKind.None;
        return false;
    }
    // 호스트문채집 검수 2 N1: a round closes at a build whose queue ran out or that offered a choice (only a build that offers nothing
    // holds the refusals: the scene of M2 — a build offering two the rules do not pick held them for ever). openSince: when the round
    // that offers nothing began (-1: none open)
    public static void RoundAfter(bool ranOut, int added, float now, ref bool closed, ref float openSince)
    {
        closed = ranOut || added > 0;
        if (closed) openSince = -1f; else if (openSince < 0f) openSince = now;
    }
    // 호스트문채집 검수 2 N1: the build's memory belongs to one goal and one world — true (and the stamps set) when either changed
    // since the last build: its refusals and round are then dropped (a W1 end hid W2's; an exploration's refusals hid a goto's)
    public static bool NewScope(int goalRev, string world, ref int atRev, ref string atWorld)
    {
        world = world ?? "";
        if (atRev == goalRev && string.Equals(atWorld, world, StringComparison.Ordinal)) return false;
        atRev = goalRev; atWorld = world;
        return true;
    }
    // 호스트문채집 검수 2 N2 (HEAD 결정): while a round runs with ends in the fence not seen yet, 'nothing to pick' is not said — the next
    // build is waited for, at most RoundWaitSeconds a round; past it it is said, with 'past the wait limit'. A closed round with no
    // choice in the fence: said at once (as before). openFor: MoveRunFacts.BlindRoundFor
    public const float RoundWaitSeconds = 150f;
    public static bool RoundWait(float openFor) => openFor >= 0f && openFor <= RoundWaitSeconds;
    public static bool RoundOver(float openFor) => openFor > RoundWaitSeconds;
    public static List<int> Pick(IList<(int x, int y, int novelty, int cost)> ends, int mx, int my, bool hasDest, float dx, float dy, MoveRunParams P, IList<(int x, int y, int r)> avoid, float fence = -1f, int fillAvail = 0, IList<(float x, float y, float r)> fledZones = null, IList<(float x, float y, float r)> avoidZones = null, float meX = float.NaN, float meY = float.NaN)
    {
        float px = float.IsNaN(meX) ? mx : meX, py = float.IsNaN(meY) ? my : meY;
        var keep = new List<(int x, int y, int novelty, int cost)>(); var map = new List<int>();
        for (int i = 0; i < ends.Count; i++)
        {
            if (!Reachable(mx, my, ends[i].x, ends[i].y, P, fillAvail) || Covered(ends[i].x, ends[i].y, avoid) || FledCovered(ends[i].x, ends[i].y, fledZones) || AvoidZoneBlocked(px, py, ends[i].x, ends[i].y, avoidZones) || !InFence(ends[i].x, ends[i].y, hasDest, dx, dy, fence)) continue;
            keep.Add(ends[i]); map.Add(i);
        }
        var res = new List<int>(); foreach (int j in Order(keep, hasDest, dx, dy)) res.Add(map[j]);
        return res;
    }
    // 재검수 K3 (HEAD 결정 "가림 규칙을 또 손보지 말고 근본으로") · 재검수 K4 (HEAD 결정): a build's route plans alternate between Pick's
    // order (toward the destination / the most not-seen ground) and the ends nearest the body (Manhattan, then the cheaper way; the
    // same reach and avoid filter) — main, near, main, near; an end in both is taken once, the next one stands in. The choices are
    // offered in plan order, so the first one offered is the main order's when it fits (the rules take the first). A near end that
    // fits is still planned at every build, whatever the size of a far band refused by the limits (K3). A dest step's near ends are
    // only those whose straight line to the destination is at most the body's own + NearDestSlackTiles (no digging away behind)
    public const float NearDestSlackTiles = 4f;
    public static List<int> NearOrder(IList<(int x, int y, int novelty, int cost)> ends, int mx, int my, MoveRunParams P, IList<(int x, int y, int r)> avoid, bool hasDest = false, float dx = 0f, float dy = 0f, float fence = -1f, int fillAvail = 0, IList<(float x, float y, float r)> fledZones = null, IList<(float x, float y, float r)> avoidZones = null, float meX = float.NaN, float meY = float.NaN)
    {
        float px = float.IsNaN(meX) ? mx : meX, py = float.IsNaN(meY) ? my : meY;
        var idx = new List<int>();
        float bodyLine = (float)Math.Sqrt((mx - dx) * (mx - dx) + (my - dy) * (my - dy));
        bool Toward(int i) => !hasDest || Math.Sqrt((ends[i].x - dx) * (ends[i].x - dx) + (ends[i].y - dy) * (ends[i].y - dy)) <= bodyLine + NearDestSlackTiles;
        for (int i = 0; i < ends.Count; i++) if (Reachable(mx, my, ends[i].x, ends[i].y, P, fillAvail) && !Covered(ends[i].x, ends[i].y, avoid) && !FledCovered(ends[i].x, ends[i].y, fledZones) && !AvoidZoneBlocked(px, py, ends[i].x, ends[i].y, avoidZones) && Toward(i) && InFence(ends[i].x, ends[i].y, hasDest, dx, dy, fence)) idx.Add(i);
        int M(int i) => Math.Abs(ends[i].x - mx) + Math.Abs(ends[i].y - my);
        idx.Sort((a, b) => { int c = M(a).CompareTo(M(b)); if (c == 0) c = ends[a].cost.CompareTo(ends[b].cost); return c != 0 ? c : a.CompareTo(b); });
        return idx;
    }
    public static Queue BuildQueue(IList<(int x, int y, int novelty, int cost)> ends, int mx, int my, MoveRunParams p,
        IList<(int x, int y, int r)> avoid, bool hasDest, float dx, float dy, float fence, int fillAvail = 0, IList<(float x, float y, float r)> fledZones = null, IList<(float x, float y, float r)> avoidZones = null, float meX = float.NaN, float meY = float.NaN, bool fenceFallback = false)
    {
        float effFence = fenceFallback ? -1f : fence;
        var near = fenceFallback
            ? new List<int>()
            : NearOrder(ends, mx, my, p, avoid, hasDest, dx, dy, effFence, fillAvail, fledZones, avoidZones, meX, meY);
        var main = Pick(ends, mx, my, hasDest, dx, dy, p, avoid, effFence, fillAvail, fledZones, avoidZones, meX, meY);
        return new Queue(near, main) { Fenced = fenceFallback ? 0 : FencedOut(ends, mx, my, p, hasDest, dx, dy, fence, fillAvail) };
    }

    // the build's plan order: Next gives the next end not given yet from the queue whose turn it is (main first, then near, …; that
    // queue empty: the other), -1 none left. Planned: a route plan was spent on the last one — the turn passes to the other queue
    // (an end skipped without a plan keeps the turn)
    public sealed class Queue
    {
        readonly List<int> _near, _main; readonly HashSet<int> _given = new HashSet<int>(); int _ni, _mi; bool _lastNear, _nearTurn;
        public int NearPlans { get; private set; }
        public int Fenced { get; set; }   // 호스트문채집 검수 1 M2: the ends past the dest step's fence, left out of both orders (for the build's note)
        public Queue(List<int> near, List<int> main) { _near = near ?? new List<int>(); _main = main ?? new List<int>(); }
        public int Next()
        {
            int i = _nearTurn ? Take(_near, ref _ni) : Take(_main, ref _mi);
            if (i >= 0) { _lastNear = _nearTurn; return i; }
            i = _nearTurn ? Take(_main, ref _mi) : Take(_near, ref _ni);
            _lastNear = !_nearTurn; return i;
        }
        public void Planned() { if (_lastNear) NearPlans++; _nearTurn = !_lastNear; }
        int Take(List<int> q, ref int at) { while (at < q.Count) { int i = q[at++]; if (_given.Add(i)) return i; } return -1; }
    }
    // Checks wall, fill, and walked-tile limits against normalized non-negative bounds.
    public static string WayNo(int walls, int fills, int pathTiles, MoveRunParams P, bool pureWallEnd = false)
    {
        int maxWalls = Math.Max(0, P.DigBlindMaxWalls);
        int maxFills = Math.Max(0, P.DigBlindMaxFills);
        int maxWalk = Math.Max(0, P.DigBlindMaxWalkTiles);
        if (!(P.DigBlindUnlimitedWalls && pureWallEnd && fills == 0) && walls > maxWalls) return $"부술 벽 {walls}개(한도 {maxWalls})";
        if (fills > maxFills) return $"메울 칸 {fills}개(한도 {maxFills})";
        int walk = Math.Max(0, pathTiles - walls - fills);
        if (walk > maxWalk) return $"걷는 길 {walk}칸(한도 {maxWalk})";
        return null;
    }

    private const long FillCapKeyBit = 0x0200000000000000L;
    public static long PlanKeyWithFills(long baseKey, int maxFills)
    {
        if (maxFills < 0) return baseKey;
        int cap = Math.Min(maxFills, 511);
        return baseKey ^ FillCapKeyBit ^ ((long)cap << 48);
    }

    // Remaining cumulative fill budget for a dig run (-1 when unlimited).
    public static int RemainingFillBudget(int maxFills, int filled)
        => maxFills < 0 ? -1 : Math.Max(0, maxFills - Math.Max(0, filled));

    // True when a bounded dig run has already reached its cumulative fill cap.
    public static bool FillBudgetReached(int maxFills, int filled)
        => maxFills >= 0 && filled >= maxFills;

    // Suppresses per-endpoint block notices when an open walk or observed-map dig already exists outside the watch path.
    public static bool ShouldSuppressBlindBlocks(bool fromWatch, bool hasOpenWalk, bool hasJudgeDig)
        => !fromWatch && (hasOpenWalk || hasJudgeDig);

    // Marks the goal-level frontier pending flag when dig-explore mode is active or no open walk or observed-map dig is available.
    public static bool ShouldSetFrontierPending(bool hasOpenWalk, bool hasJudgeDig, bool digMode = false)
        => digMode || (!hasOpenWalk && !hasJudgeDig);

    // Rejects a zero-wall, zero-fill frontier plan when walkable ends are excluded and the plan is not a confirmed partial leg.
    public static bool RejectZeroWalkEnd(bool excludeWalk, int walls, int fills, bool partial, bool walkComplete)
        => excludeWalk && walls == 0 && fills == 0 && (!partial || !walkComplete);

    // Rejects an empty blind-dig end (not a wall/root tile) already within arrival radius.
    public static bool IsAlreadyArrivedEmptyEnd(bool digWall, float distToEnd, float arriveTiles)
        => !digWall && distToEnd <= arriveTiles;

    // Rejects a stale non-deep empty frontier end whose tile and cardinal neighbors are all already known/visible.
    public static bool IsStaleKnownFrontierEnd(bool deep, bool digWall, bool hasUnseenNeighbor)
        => !deep && !digWall && !hasUnseenNeighbor;

    // Returns the active dig-out limits; clones params when watch recovery or unlimited wall digging applies.
    public static MoveRunParams EffectiveParams(MoveRunParams p, bool fromWatch, bool unlimitedWalls = false)
    {
        p = p ?? MoveRunParams.Default;
        bool needWatch = fromWatch && (p.DigBlindMaxWalls <= 0 || p.DigBlindMaxFills <= 0);
        if (!needWatch && !unlimitedWalls) return p;
        var clone = p.Clone();
        if (needWatch)
        {
            if (clone.DigBlindMaxWalls <= 0) clone.DigBlindMaxWalls = MoveRunParams.DefaultDigBlindMaxWalls;
            if (clone.DigBlindMaxFills <= 0) clone.DigBlindMaxFills = MoveRunParams.DefaultDigBlindMaxFills;
            if (clone.DigBlindMaxWalkTiles <= 0) clone.DigBlindMaxWalkTiles = MoveRunParams.DefaultDigBlindMaxWalkTiles;
        }
        if (unlimitedWalls) clone.DigBlindUnlimitedWalls = true;
        return clone;
    }

    // Decides whether layer-2b dig-out should enter the deep frontier tier.
    public static bool ShouldEnterDeepTier(bool digMode, int added, int addedWallMass, int deepCount)
        => deepCount > 0 && (!digMode ? added == 0 : addedWallMass == 0);

    // True when the deep tier runs only to append one pure-wall candidate after non-wall candidates were already added in tier 0.
    public static bool IsPureWallBonusTier(int tier, bool digMode, int tier0Added)
        => tier == 1 && digMode && tier0Added > 0;

    // Sums completed walls with active walls only while the current tunnel skill is running.
    public static int DigExploreTotalWalls(int finishedWalls, int currentWalls, bool currentRunning)
        => Math.Max(0, finishedWalls) + (currentRunning ? Math.Max(0, currentWalls) : 0);

    // Order-independent hash of banned fill cells and disabled fill kinds.
    public static int FillBanHash(ICollection<(int x, int y)> cells, ICollection<FillKind> kinds)
        => AIFillCross.ComputeBanHash(cells, kinds);

    // Hashes the fill capability signature across all 7 kind subsets saturated at maxFills + 1.
    public static int FillSig(FillCaps caps, int maxFills, int banHash)
    {
        int cap = Math.Max(0, maxFills);
        if (caps == null || cap == 0) return 0;
        unchecked
        {
            uint h = 2166136261u;
            void Mix(int v) { h ^= (uint)v; h *= 16777619u; }
            Mix(cap);
            Mix(banHash);
            int canBits = (caps.Can(FillKind.Water) ? 1 : 0) | (caps.Can(FillKind.Pit) ? 2 : 0) | (caps.Can(FillKind.Lava) ? 4 : 0);
            Mix(canBits);
            int sat = cap + 1;
            var kinds = new[] { FillKind.Water, FillKind.Pit, FillKind.Lava };
            for (int mask = 1; mask < 8; mask++)
            {
                int supply = 0;
                foreach (var it in caps.Items)
                {
                    bool any = false;
                    for (int k = 0; k < 3; k++) if ((mask & (1 << k)) != 0 && AIFillCross.Usable(it, kinds[k])) { any = true; break; }
                    if (any) supply += it.N;
                }
                Mix(Math.Min(supply, sat));
            }
            return (int)(h == 0 ? 1u : h);
        }
    }

    public static bool FrontierJobStale(int jobNoNewGen, int nonewGen, bool jobTrapped, bool trappedNow, int jobFillSig = 0, int fillSig = 0, bool jobUnlimitedWalls = false, bool unlimitedWalls = false)
        => jobNoNewGen != nonewGen || jobTrapped != trappedNow || jobFillSig != fillSig || jobUnlimitedWalls != unlimitedWalls;

    public static bool FrontierCacheValid(bool hasFrontier, int frontierNoNewGen, int nonewGen, bool frontierTrapped, bool trappedNow, int frontierFillSig = 0, int fillSig = 0, bool frontierUnlimitedWalls = false, bool unlimitedWalls = false)
        => hasFrontier && frontierNoNewGen == nonewGen && frontierTrapped == trappedNow && frontierFillSig == fillSig && frontierUnlimitedWalls == unlimitedWalls;

    // Freshness check for starting a background frontier refresh; throttles restarts while open-walk exploration is active.
    public static bool FrontierCacheFresh(bool have, float age, int moved, bool hasOpenWalk)
        => have && (hasOpenWalk ? (age < 20f || (age < 40f && moved <= 40)) : (age < 20f && moved <= 10));

    // Usability check for consuming the cached frontier result; widens travel distance tolerance during open-walk exploration.
    public static bool FrontierCacheUsable(bool have, float age, int moved, bool hasOpenWalk)
        => have && age < 60f && moved <= (hasOpenWalk ? 48 : 20);

    // Per-frame shared frontier expansion budget across members (urgent blocked members keep priority; background members share frameCap).
    public static int FrontierStepBudget(int frameUsed, bool urgent, int frameCap = 400, int bgCap = 100, int urgentMin = 100)
    {
        int remain = frameCap - Math.Max(0, frameUsed);
        if (urgent) return Math.Max(urgentMin, remain);
        if (remain <= 0) return 0;
        return Math.Min(bgCap, remain);
    }

    public const int FrontierMaxManhattan = 160;
    public static bool FrontierInRange(int sx, int sy, int tx, int ty, int maxManhattan = FrontierMaxManhattan)
        => Math.Abs((long)tx - sx) + Math.Abs((long)ty - sy) <= maxManhattan;

    // Per-frame shared wall-clock ms budget across members for background frontier jobs.
    public static double FrontierStepTimeBudgetMs(double frameMsUsed, bool urgent, double frameMsCap = 2.0, double urgentMinMs = 0.5)
    {
        double remain = frameMsCap - Math.Max(0.0, frameMsUsed);
        return urgent ? Math.Max(urgentMinMs, remain) : Math.Max(0.0, remain);
    }

    public enum BlindRejectKind : byte { None = 0, WallLimit = 1, WalkLimit = 2, Explosive = 3, BaseEdge = 4, PlacedWall = 5, OutOfRange = 6, Fenced = 7, ZeroWalls = 8, NoPath = 9, FillLimit = 10, FillShort = 11, FledZone = 12 }

    public static BlindRejectKind FromPlanBlock(AITunnelSearch.PlanBlockKind block)
    {
        switch (block)
        {
            case AITunnelSearch.PlanBlockKind.BaseEdge: return BlindRejectKind.BaseEdge;
            case AITunnelSearch.PlanBlockKind.Explosive: return BlindRejectKind.Explosive;
            case AITunnelSearch.PlanBlockKind.FillLimit: return BlindRejectKind.FillLimit;
            default: return BlindRejectKind.NoPath;
        }
    }

    public struct BlindRejectCounts
    {
        public int WallLimit, WalkLimit, Explosive, BaseEdge, PlacedWall, OutOfRange, Fenced, ZeroWalls, NoPath, FillLimit, FillShort, FledZone;
        public int ReportedTotal => WallLimit + Explosive + BaseEdge + PlacedWall + OutOfRange + WalkLimit + FillLimit + FillShort + FledZone;
        public void Add(BlindRejectKind kind)
        {
            switch (kind)
            {
                case BlindRejectKind.WallLimit: WallLimit++; break;
                case BlindRejectKind.WalkLimit: WalkLimit++; break;
                case BlindRejectKind.Explosive: Explosive++; break;
                case BlindRejectKind.BaseEdge: BaseEdge++; break;
                case BlindRejectKind.PlacedWall: PlacedWall++; break;
                case BlindRejectKind.OutOfRange: OutOfRange++; break;
                case BlindRejectKind.Fenced: Fenced++; break;
                case BlindRejectKind.ZeroWalls: ZeroWalls++; break;
                case BlindRejectKind.NoPath: NoPath++; break;
                case BlindRejectKind.FillLimit: FillLimit++; break;
                case BlindRejectKind.FillShort: FillShort++; break;
                case BlindRejectKind.FledZone: FledZone++; break;
            }
        }
    }

    // Formats the zero-offer note from the confirmed rejection categories when all frontier ends were inspected.
    public static string NoOfferNote(int frontierCount, bool ranOut, in BlindRejectCounts c)
    {
        if (!ranOut) return "";
        int wallLimit = c.WallLimit;
        int explosive = c.Explosive;
        int baseEdge = c.BaseEdge + c.PlacedWall;
        int distance = c.OutOfRange + c.WalkLimit;
        int fillLimit = c.FillLimit;
        int fillShort = c.FillShort;
        int fledZone = c.FledZone;
        int reasonTotal = wallLimit + explosive + baseEdge + distance + fillLimit + fillShort + fledZone;
        if (reasonTotal > 0)
        {
            var parts = new List<string>(7);
            if (wallLimit > 0) parts.Add($"벽 한도 초과 {wallLimit}곳");
            if (explosive > 0) parts.Add($"폭발 벽 {explosive}곳");
            if (baseEdge > 0) parts.Add($"기지 둘레 {baseEdge}곳");
            if (distance > 0) parts.Add($"거리 초과 {distance}곳");
            if (fillLimit > 0) parts.Add($"메우기 한도 초과 {fillLimit}곳");
            if (fillShort > 0) parts.Add($"메우기 블록 부족 {fillShort}곳");
            if (fledZone > 0) parts.Add($"도주 구역 차단 {fledZone}곳");
            return $"안 본 땅으로 파 나갈 길 없음(살핀 {reasonTotal}곳: {string.Join(", ", parts)})";
        }
        if (frontierCount <= 0)
            return "안 본 땅으로 파 나갈 길 없음(주변에 닿는 미탐험 끝 없음)";
        return "";
    }

    // Formats a layer-2b frontier dig-out candidate description with wall/fill heading, obstacle summary, and novelty wording.
    public static string FormatDigOutDesc(string why, string dir, int tx, int ty, float dist, int pathCount,
        int wallCount, string wallSummary, int fillCount, string fillSummary, bool hasWater, bool hasPit, bool hasLava,
        float secs, int novelty, bool deep, string tail)
    {
        string wallDetail = wallCount > 0 ? $"({wallSummary})" : "";
        string fillDetail = fillCount > 0 && !string.IsNullOrEmpty(fillSummary) ? $"({fillSummary})" : "";
        string head;
        string obstacles;
        if (wallCount > 0 && fillCount > 0)
        {
            head = "벽을 파고 메워 안 본 땅으로";
            obstacles = $"부술 벽 {wallCount}개{wallDetail}, 메울 칸 {fillCount}개{fillDetail}";
        }
        else if (wallCount == 0 && fillCount > 0)
        {
            string kindObj = AIFillCross.FillKindsWordObj(hasWater, hasPit, hasLava);
            head = $"{(kindObj != "" ? kindObj : "물·구덩이를")} 메워 안 본 땅으로";
            obstacles = $"메울 칸 {fillCount}개{fillDetail}";
        }
        else
        {
            head = "벽을 파서 안 본 땅으로";
            obstacles = $"부술 벽 {wallCount}개{wallDetail}";
        }
        string noveltyText = deep
            ? $"거기 서면 새로 보일 땅 {novelty}칸."
            : (novelty >= 64 ? "너머 안 본 땅 64칸+." : $"너머 안 본 땅 {novelty}칸.");
        return $"{head} — {why}. {dir}쪽 ({tx},{ty}) {dist:F0}칸. 아는 길 {pathCount}칸, {obstacles}, 예상 약 {secs:F0}초. {noveltyText}{tail}";
    }
}
