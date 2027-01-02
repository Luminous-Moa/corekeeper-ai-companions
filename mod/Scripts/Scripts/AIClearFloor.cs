// Domain owner for GoalKind.ClearFloor: bounded area tracking, multi-screen targets, candidates, approach, and AreaEnd verdict.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;

public static class AIClearFloor
{
    private const int MaxBatchTargets = 16;
    private const int MaxRingChecks = 4096;
    private const int MaxUnseenSample = 16;

    private sealed class ClearSession
    {
        public int MinX, MinY, MaxX, MaxY;
        public long TotalTiles;
        public ObjectID FilterItem;
        public readonly HashSet<int2> SeenTiles = new HashSet<int2>();
        public readonly HashSet<int2> KnownTargets = new HashSet<int2>();
        public readonly HashSet<int2> DoneTiles = new HashSet<int2>();
        public readonly Dictionary<int2, string> BlockedTiles = new Dictionary<int2, string>();
        public bool ApproachExhausted;
        public bool FinalReady;
        public string FinalBasis = "";

        public bool InArea(int2 t) => TotalTiles > 0 && t.x >= MinX && t.x <= MaxX && t.y >= MinY && t.y <= MaxY;
        public bool AllSeen => TotalTiles > 0 && (long)SeenTiles.Count >= TotalTiles;
    }

    private sealed class AgentState
    {
        public string NoChoiceWhy = "";
        public bool HoeMissing;
        public List<string> HoeMissingRelated = new List<string>();
        public bool ZeroTargets;

        public void ResetBuild()
        {
            NoChoiceWhy = "";
            HoeMissing = false;
            HoeMissingRelated = new List<string>();
            ZeroTargets = false;
        }
    }

    private static readonly ConditionalWeakTable<AIGoal, ClearSession> _sessions = new ConditionalWeakTable<AIGoal, ClearSession>();
    private static readonly Dictionary<string, AgentState> _agents = new Dictionary<string, AgentState>(StringComparer.Ordinal);

    private static AgentState S
    {
        get
        {
            string id = AIAgent.Cur?.Id ?? "";
            if (!_agents.TryGetValue(id, out var st)) _agents[id] = st = new AgentState();
            return st;
        }
    }

    public static string NoChoiceWhy => S.NoChoiceWhy;
    public static bool HoeMissing => S.HoeMissing;
    public static List<string> HoeMissingRelated => S.HoeMissingRelated;
    public static bool ZeroTargets => S.ZeroTargets;

    private static ClearSession SessionOf(AIGoal g)
        => g != null && _sessions.TryGetValue(g, out var s) ? s : null;

    private static bool IsRunningClearSkill()
        => AIBody.Current is HoeFloorSkill && AIBody.Current.Status == SkillStatus.Running;

    public static int DoneCount()
    {
        var s = SessionOf(AIGoals.Goal);
        return s != null ? s.DoneTiles.Count : 0;
    }

    public static void OnGoalSet(World server, Entity player, AIGoal g, PlaceRef pr)
    {
        S.ResetBuild();
        if (g == null) return;
        var session = new ClearSession { FilterItem = g.item };
        if (pr != null)
        {
            if (pr.Kind == "tile")
            {
                session.MinX = session.MaxX = pr.X;
                session.MinY = session.MaxY = pr.Y;
                session.TotalTiles = 1;
            }
            else if (pr.IsShape)
            {
                session.MinX = Math.Min(pr.X, pr.X2);
                session.MaxX = Math.Max(pr.X, pr.X2);
                session.MinY = Math.Min(pr.Y, pr.Y2);
                session.MaxY = Math.Max(pr.Y, pr.Y2);
                session.TotalTiles = AIPlaces.ShapeCount(pr);
            }
        }
        _sessions.Remove(g);
        _sessions.Add(g, session);
    }

    private static void RefreshVisible(World server, Entity player, ClearSession session, AIObservation o)
    {
        if (session == null || session.TotalTiles <= 0 || server == null || !server.IsCreated) return;
        float3 me = o != null ? o.pos : AIBody.Pos(server, player);
        float2 half = o != null ? o.half : AIVision.HalfExtents();
        var tr = new AITileReader(server);
        if (!tr.Ok) return;
        var map = AIHoeFloor.ReadTileMap(server);
        var view = AIVision.ViewRect(me, half);
        int x0 = math.max(session.MinX, view.X0);
        int x1 = math.min(session.MaxX, view.X1);
        int y0 = math.max(session.MinY, view.Y0);
        int y1 = math.min(session.MaxY, view.Y1);
        if (x0 > x1 || y0 > y1) return;

        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                var t = new int2(x, y);
                if (!AIVision.CanSee(me, (float2)t, half)) continue;
                if (!tr.Loaded(t, out bool bare) || bare) continue;
                session.SeenTiles.Add(t);
                if (AIHoeFloor.TryNaturalFloorAt(server, tr, map, t, out _, out _, out var oid, out _)
                    && (session.FilterItem == ObjectID.None || oid == session.FilterItem))
                {
                    session.DoneTiles.Remove(t);
                    session.KnownTargets.Add(t);
                }
                else
                {
                    session.KnownTargets.Remove(t);
                    session.BlockedTiles.Remove(t);
                }
            }
        }
    }

    private static void FinalizeArea(ClearSession session, string basis)
    {
        if (session == null) return;
        session.FinalReady = true;
        session.FinalBasis = basis ?? "";
    }

    private static string BuildBasis(ClearSession session)
    {
        if (session == null || session.BlockedTiles.Count == 0) return "";
        var reasons = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in session.BlockedTiles)
        {
            if (string.IsNullOrEmpty(kv.Value) || !seen.Add(kv.Value)) continue;
            reasons.Add(kv.Value);
            if (reasons.Count >= 3) break;
        }
        return string.Join("; ", reasons);
    }

    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey, Func<int2, bool> canReach = null)
    {
        var res = new List<AICandidate>();
        var st = S;
        st.ResetBuild();
        var g = AIGoals.Goal;
        if (g == null || !g.IsReal || g.kind != GoalKind.ClearFloor) return res;
        var session = SessionOf(g);
        if (session == null || session.TotalTiles <= 0)
        {
            st.ZeroTargets = true;
            st.NoChoiceWhy = "지정 구역에 치울 자연 바닥이 없음";
            return res;
        }

        RefreshVisible(server, player, session, o);

        if (!AIHoeFloor.BestHoe(server, player, out _, out _, out int maxSize, out bool resizable))
        {
            st.HoeMissing = true;
            string why = AIToolFacts.Missing(server, player, ToolKind.Hoe, out var rel);
            st.HoeMissingRelated = rel ?? new List<string>();
            st.NoChoiceWhy = why;
            if (!IsRunningClearSkill() && (session.DoneTiles.Count > 0 || session.KnownTargets.Count > 0))
            {
                FinalizeArea(session, why);
                AIGoals.CheckSoon();
            }
            return res;
        }

        var inViewTargets = new List<int2>();
        foreach (var t in session.KnownTargets)
        {
            if (session.BlockedTiles.ContainsKey(t)) continue;
            if (AIVision.CanSee(o.pos, (float2)t, o.half)) inViewTargets.Add(t);
        }

        var workable = new List<int2>();
        if (inViewTargets.Count > 0)
        {
            int2 minT = inViewTargets[0], maxT = inViewTargets[0];
            for (int i = 1; i < inViewTargets.Count; i++)
            {
                minT = math.min(minT, inViewTargets[i]);
                maxT = math.max(maxT, inViewTargets[i]);
            }
            var region = AIHoeFloor.ReadRegion(server, player, minT, maxT, maxSize);
            var ctx = new HoeFloorPressCtx
            {
                FilterItemId = (int)session.FilterItem,
                MaxGain = -1,
                InArea = t => session.InArea(t),
            };
            for (int i = 0; i < inViewTargets.Count; i++)
            {
                var t = inViewTargets[i];
                var choice = AIHoeFloor.ChooseAt(region, t, maxSize, resizable, ctx);
                if (!choice.Found)
                {
                    if (choice.BlockTag != "unknown")
                        session.BlockedTiles[t] = string.IsNullOrEmpty(choice.Why) ? "보호 또는 면역 칸" : choice.Why;
                    continue;
                }
                workable.Add(t);
            }
        }

        if (workable.Count > 0)
        {
            var tr = new AITileReader(server);
            HashSet<int2> blocked;
            try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
            var actionable = new List<int2>();
            for (int i = 0; i < workable.Count; i++)
            {
                var t = workable[i];
                if (math.distance(o.pos.xz, (float2)t) <= AIHoeFloor.HoeReach)
                {
                    actionable.Add(t);
                    continue;
                }
                if (canReach == null)
                {
                    actionable.Add(t);
                    continue;
                }
                var shut = AIEdge.ShutDoorsNear(server, t, 1);
                var stands = AIHoeFloor.CollectStands(server, player, tr, o.pos, t, blocked, shut);
                for (int j = 0; j < stands.Count; j++)
                    if (canReach(stands[j].Tile)) { actionable.Add(t); break; }
            }

            if (actionable.Count > 0)
            {
                var ordered = AIHoeFloorRules.OrderTargetsSafeFirst(
                    actionable,
                    t => AIHoeFloor.HasSafeStand(server, player, tr, o.pos, t, blocked, AIEdge.ShutDoorsNear(server, t, 1)),
                    o.pos.xz);
                int take = math.min(MaxBatchTargets, ordered.Count);
                var batch = ordered.GetRange(0, take);
                var first = batch[0];
                string key = $"clear_floor:{first.x},{first.y}";
                if (key != curKey)
                {
                    var req = new HoeFloorRequest
                    {
                        Targets = batch,
                        FilterItem = session.FilterItem,
                        InArea = t => session.InArea(t),
                        WaitPull = false,
                        LiveMaxGain = null,
                        Key = key,
                        OnPress = (t, dug, skip) => OnPressResult(g, t, dug, skip),
                    };
                    res.Add(new AICandidate
                    {
                        kind = "clear_floor",
                        key = key,
                        tile = first,
                        itemId = session.FilterItem,
                        progress = true,
                        targetLabel = $"바닥 청소 ({first.x},{first.y})",
                        clearFloor = req,
                    });
                }
                return res;
            }
        }

        if (TryPickApproachTarget(session, workable, o.pos, o.half, null, out int2 approachTile))
        {
            if (AIBrain.DestApproachOn) return res;
            string dkey = $"dig:{approachTile.x},{approachTile.y}";
            if (dkey != curKey)
            {
                res.Add(new AICandidate
                {
                    kind = "dig",
                    key = dkey,
                    tile = approachTile,
                    digWall = false,
                    digArrive = 1.5f,
                    progress = true,
                    targetLabel = $"바닥 청소 ({approachTile.x},{approachTile.y})",
                });
            }
            return res;
        }

        if (session.AllSeen && !IsRunningClearSkill())
        {
            if (session.DoneTiles.Count == 0 && session.KnownTargets.Count == 0 && session.BlockedTiles.Count == 0)
            {
                st.ZeroTargets = true;
                st.NoChoiceWhy = "지정 구역에 치울 자연 바닥이 없음";
                return res;
            }
            FinalizeArea(session, BuildBasis(session));
            AIGoals.CheckSoon();
        }
        return res;
    }

    private static bool TryFindNearestUnseen(ClearSession session, float2 me, out int2 best, bool ignoreExhausted = false)
    {
        best = default;
        if (session == null || session.AllSeen || (!ignoreExhausted && session.ApproachExhausted)) return false;
        int cx = math.clamp((int)math.round(me.x), session.MinX, session.MaxX);
        int cy = math.clamp((int)math.round(me.y), session.MinY, session.MaxY);

        bool IsOpen(int2 t) => !session.SeenTiles.Contains(t) && !session.BlockedTiles.ContainsKey(t);
        var center = new int2(cx, cy);
        if (IsOpen(center)) { best = center; return true; }

        long maxR = Math.Max(
            Math.Max((long)cx - session.MinX, (long)session.MaxX - cx),
            Math.Max((long)cy - session.MinY, (long)session.MaxY - cy));
        int checks = 0;
        bool found = false;
        int2 foundTile = default;
        float bestD = float.MaxValue;

        void Test(int x, int y)
        {
            checks++;
            var t = new int2(x, y);
            if (!IsOpen(t)) return;
            float d = math.distancesq(me, (float2)t);
            if (!found || d < bestD) { found = true; bestD = d; foundTile = t; }
        }

        for (long r = 1; r <= maxR && checks < MaxRingChecks; r++)
        {
            long lx = Math.Max(session.MinX, cx - r);
            long rx = Math.Min(session.MaxX, cx + r);
            long by = Math.Max(session.MinY, cy - r);
            long ty = Math.Min(session.MaxY, cy + r);

            if (cy - r >= session.MinY)
                for (long x = lx; x <= rx && checks < MaxRingChecks; x++) Test((int)x, (int)(cy - r));
            if (cy + r <= session.MaxY)
                for (long x = lx; x <= rx && checks < MaxRingChecks; x++) Test((int)x, (int)(cy + r));
            if (cx - r >= session.MinX)
                for (long y = by + 1; y <= ty - 1 && checks < MaxRingChecks; y++) Test((int)(cx - r), (int)y);
            if (cx + r <= session.MaxX)
                for (long y = by + 1; y <= ty - 1 && checks < MaxRingChecks; y++) Test((int)(cx + r), (int)y);
            if (found) { best = foundTile; return true; }
        }

        // Bounded stride fallback for very large partially explored rectangles.
        long w = (long)session.MaxX - session.MinX + 1;
        long h = (long)session.MaxY - session.MinY + 1;
        long sx = Math.Max(1L, w / 32);
        long sy = Math.Max(1L, h / 32);
        for (long x = session.MinX; x <= session.MaxX; x += sx)
            for (long y = session.MinY; y <= session.MaxY; y += sy)
            {
                var t = new int2((int)x, (int)y);
                if (!IsOpen(t)) continue;
                float d = math.distancesq(me, (float2)t);
                if (!found || d < bestD) { found = true; bestD = d; best = t; }
            }
        if (found) return true;
        var corner = new int2(session.MaxX, session.MaxY);
        if (IsOpen(corner)) { best = corner; return true; }
        return false;
    }

    private static void CollectUnseenSample(ClearSession session, int maxCount, HashSet<int2> exclude, List<(int x, int y)> dst)
    {
        if (session == null || session.AllSeen || maxCount <= 0) return;
        int checks = 0;
        long w = (long)session.MaxX - session.MinX + 1;
        long h = (long)session.MaxY - session.MinY + 1;
        long sx = session.TotalTiles <= MaxRingChecks ? 1L : Math.Max(1L, w / 32);
        long sy = session.TotalTiles <= MaxRingChecks ? 1L : Math.Max(1L, h / 32);
        for (long x = session.MinX; x <= session.MaxX && dst.Count < maxCount && checks < MaxRingChecks; x += sx)
            for (long y = session.MinY; y <= session.MaxY && dst.Count < maxCount && checks < MaxRingChecks; y += sy)
            {
                checks++;
                var t = new int2((int)x, (int)y);
                if (session.SeenTiles.Contains(t) || (exclude != null && exclude.Contains(t))) continue;
                dst.Add((t.x, t.y));
            }
        if (dst.Count == 0 && TryFindNearestUnseen(session, new float2(session.MinX, session.MinY), out int2 one, ignoreExhausted: true)
            && (exclude == null || !exclude.Contains(one)))
            dst.Add((one.x, one.y));
    }

    private static bool TryPickApproachTarget(ClearSession session, List<int2> inViewWorkable, float3 me, float2 half, string stickyTargetKey, out int2 pick)
    {
        pick = default;
        var candidates = new List<int2>();
        var seen = new HashSet<int2>();
        if (TryFindNearestUnseen(session, me.xz, out int2 unseen) && seen.Add(unseen))
            candidates.Add(unseen);
        foreach (var t in session.KnownTargets)
        {
            if (session.BlockedTiles.ContainsKey(t)) continue;
            if (!AIVision.CanSee(me, (float2)t, half) && seen.Add(t))
                candidates.Add(t);
        }
        if (inViewWorkable != null)
            for (int i = 0; i < inViewWorkable.Count; i++)
                if (seen.Add(inViewWorkable[i])) candidates.Add(inViewWorkable[i]);
        if (candidates.Count == 0) return false;

        if (!string.IsNullOrEmpty(stickyTargetKey))
        {
            for (int i = 0; i < candidates.Count; i++)
                if ($"clear_floor:{candidates[i].x},{candidates[i].y}" == stickyTargetKey) { pick = candidates[i]; return true; }
        }
        pick = candidates[0];
        float bestD = math.distancesq(me.xz, (float2)pick);
        for (int i = 1; i < candidates.Count; i++)
        {
            float d = math.distancesq(me.xz, (float2)candidates[i]);
            if (d < bestD) { bestD = d; pick = candidates[i]; }
        }
        return true;
    }

    public static void OnPressResult(AIGoal g, int2 target, List<int2> dugTiles, string skipWhy)
    {
        var session = SessionOf(g);
        if (session == null) return;
        if (dugTiles != null)
        {
            for (int i = 0; i < dugTiles.Count; i++)
            {
                var d = dugTiles[i];
                if (!session.InArea(d)) continue;
                session.DoneTiles.Add(d);
                session.KnownTargets.Remove(d);
                session.BlockedTiles.Remove(d);
            }
        }
        if (!string.IsNullOrEmpty(skipWhy) && !session.DoneTiles.Contains(target))
            session.BlockedTiles[target] = skipWhy;
    }

    public static void NoteApproachBlocked(AIGoal g, int2 target, string why)
    {
        var session = SessionOf(g);
        if (session == null) return;
        string msg = string.IsNullOrEmpty(why) ? "도달 불가" : why;
        if (session.InArea(target) && !session.DoneTiles.Contains(target))
            session.BlockedTiles[target] = msg;
        foreach (var t in session.KnownTargets)
            if (!session.DoneTiles.Contains(t) && !session.BlockedTiles.ContainsKey(t))
                session.BlockedTiles[t] = msg;
        if (!session.AllSeen) session.ApproachExhausted = true;
    }

    public static void FinalizeBeforeBlock(string why)
    {
        var session = SessionOf(AIGoals.Goal);
        if (session == null) return;
        var st = S;
        if (st.ZeroTargets) return;
        if (st.HoeMissing && session.DoneTiles.Count == 0 && session.KnownTargets.Count == 0) return;
        if (session.DoneTiles.Count > 0 || session.KnownTargets.Count > 0 || session.BlockedTiles.Count > 0 || !session.AllSeen)
            FinalizeArea(session, !string.IsNullOrEmpty(why) ? why : BuildBasis(session));
    }

    public static bool AreaVerdictFor(AIGoal g, ref StepEndIn x)
    {
        var session = SessionOf(g);
        if (session == null || !session.FinalReady) return false;
        var heldInput = new List<(int x, int y)>();
        var heldSet = new HashSet<int2>();
        int blockedUnseen = 0;
        foreach (var t in session.KnownTargets)
            if (!session.DoneTiles.Contains(t) && heldSet.Add(t)) heldInput.Add((t.x, t.y));
        foreach (var kv in session.BlockedTiles)
        {
            if (!session.DoneTiles.Contains(kv.Key) && heldSet.Add(kv.Key))
            {
                heldInput.Add((kv.Key.x, kv.Key.y));
                if (!session.SeenTiles.Contains(kv.Key)) blockedUnseen++;
            }
        }
        long unseenRemaining = Math.Max(0L, (session.TotalTiles - session.SeenTiles.Count) - blockedUnseen);
        if (unseenRemaining > 0)
            CollectUnseenSample(session, MaxUnseenSample, heldSet, heldInput);

        var v = AIAreaVerdict.Of(session.DoneTiles.Count, null, heldInput, (px, py) => session.InArea(new int2(px, py)));
        long totalHeld = Math.Max((long)v.Held.Count, (long)heldSet.Count + unseenRemaining);
        int heldCut = (int)Math.Min(int.MaxValue, totalHeld);

        x.Path = StepPath.AreaEnd;
        x.AreaStep = true;
        x.DoneN = v.DoneN;
        x.GroundCut = 0;
        x.HeldCut = heldCut;
        x.RootCut = 0;
        x.HeldTiles = v.Held;
        x.Basis = session.FinalBasis;
        if (heldCut > 0) x.EndWhy = null;
        return true;
    }

    public static bool GoalDone(World server, Entity player, out string note)
    {
        note = "";
        var g = AIGoals.Goal;
        var session = SessionOf(g);
        if (session == null) return false;
        if (IsRunningClearSkill()) return false;
        if (!session.FinalReady)
        {
            RefreshVisible(server, player, session, null);
            if (session.AllSeen && session.KnownTargets.Count == 0 && session.BlockedTiles.Count == 0 && session.DoneTiles.Count > 0)
                FinalizeArea(session, "");
        }
        if (!session.FinalReady) return false;
        note = $"자연 바닥 {session.DoneTiles.Count}칸 청소";
        return true;
    }

    public static string StallNote(World server, Entity player)
    {
        var st = S;
        if (!string.IsNullOrEmpty(st.NoChoiceWhy)) return st.NoChoiceWhy;
        var session = SessionOf(AIGoals.Goal);
        if (session != null && session.BlockedTiles.Count > 0) return BuildBasis(session);
        return "바닥 청소 진행 불가";
    }

    public static AISkill Make(AICandidate c)
        => c != null && c.clearFloor != null ? new HoeFloorSkill(c.clearFloor) : null;

    public static string Stale(World server, Entity player, AICandidate c)
    {
        if (c == null || c.clearFloor == null || c.clearFloor.Targets == null || c.clearFloor.Targets.Count == 0)
            return "바닥 청소 대상이 없음";
        if (!AIHoeFloor.HasWorkingHoe(server, player))
            return "자연 바닥을 캘 수 있는 괭이가 없음";
        var tr = new AITileReader(server);
        var map = AIHoeFloor.ReadTileMap(server);
        for (int i = 0; i < c.clearFloor.Targets.Count; i++)
        {
            if (AIHoeFloor.TryNaturalFloorAt(server, tr, map, c.clearFloor.Targets[i], out _, out _, out var oid, out bool immune)
                && !immune && (c.clearFloor.FilterItem == ObjectID.None || oid == c.clearFloor.FilterItem))
                return null;
        }
        return "선택한 구역의 자연 바닥이 이미 없어짐";
    }

    private static int ProbeTileRoute(World server, Entity player, int2 target, out string routeWhy)
    {
        routeWhy = "";
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        var shut = AIEdge.ShutDoorsNear(server, target, 1);
        var stands = AIHoeFloor.CollectStands(server, player, tr, me, target, blocked, shut);
        for (int i = 0; i < stands.Count && i < 3; i++)
        {
            var plan = AIBrain.PlanC(server, player, stands[i].Tile, out string w);
            if (AIBrain.CanUseApproachPlan(plan)) return plan.path.Count;
            routeWhy = AIBrain.ApproachRouteRejectWhy(plan, w);
        }
        var direct = AIBrain.PlanC(server, player, target, out string dw);
        if (AIBrain.CanUseApproachPlan(direct)) return direct.path.Count;
        routeWhy = AIBrain.ApproachRouteRejectWhy(direct, dw);
        return -1;
    }

    public static DestApproachProbe EvaluateApproach(World server, Entity player, AIObservation o, AIGoal g, string stickyTargetKey)
    {
        var probe = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.ClearFloor) return probe;
        var session = SessionOf(g);
        if (session == null || session.FinalReady || session.TotalTiles <= 0) return probe;
        if (!AIHoeFloor.BestHoe(server, player, out _, out _, out int maxSize, out bool resizable)) return probe;

        RefreshVisible(server, player, session, o);
        float3 me = o != null ? o.pos : AIBody.Pos(server, player);
        float2 half = o != null ? o.half : AIVision.HalfExtents();

        var inViewTargets = new List<int2>();
        foreach (var t in session.KnownTargets)
            if (!session.BlockedTiles.ContainsKey(t) && AIVision.CanSee(me, (float2)t, half))
                inViewTargets.Add(t);

        var inViewWorkable = new List<int2>();
        if (inViewTargets.Count > 0)
        {
            int2 minT = inViewTargets[0], maxT = inViewTargets[0];
            for (int i = 1; i < inViewTargets.Count; i++) { minT = math.min(minT, inViewTargets[i]); maxT = math.max(maxT, inViewTargets[i]); }
            var region = AIHoeFloor.ReadRegion(server, player, minT, maxT, maxSize);
            var ctx = new HoeFloorPressCtx
            {
                FilterItemId = (int)session.FilterItem,
                MaxGain = -1,
                InArea = t => session.InArea(t),
            };
            var tr = new AITileReader(server);
            HashSet<int2> blocked;
            try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
            for (int i = 0; i < inViewTargets.Count; i++)
            {
                var t = inViewTargets[i];
                var choice = AIHoeFloor.ChooseAt(region, t, maxSize, resizable, ctx);
                if (!choice.Found) continue;
                inViewWorkable.Add(t);
                bool canNow = math.distance(me.xz, (float2)t) <= AIHoeFloor.HoeReach;
                if (!canNow)
                {
                    var stands = AIHoeFloor.CollectStands(server, player, tr, me, t, blocked, AIEdge.ShutDoorsNear(server, t, 1));
                    for (int j = 0; j < stands.Count && j < 2; j++)
                    {
                        var wp = AIBrain.PlanC(server, player, stands[j].Tile, out _, walkOnly: true);
                        if (AIBrain.CanUseApproachPlan(wp)) { canNow = true; break; }
                    }
                }
                if (canNow)
                {
                    probe.Eligible = true;
                    probe.DirectNamed = true;
                    probe.HasAlternative = false;
                    probe.CanActNow = true;
                    probe.RouteSteps = 0;
                    probe.X = t.x;
                    probe.Y = t.y;
                    probe.Prefix = "바닥 청소 접근";
                    probe.TargetLabel = $"바닥 청소 ({t.x},{t.y})";
                    probe.TargetKey = $"clear_floor:{t.x},{t.y}";
                    return probe;
                }
            }
        }

        if (!TryPickApproachTarget(session, inViewWorkable, me, half, stickyTargetKey, out int2 pick)) return probe;

        int steps = ProbeTileRoute(server, player, pick, out string why);
        probe.Eligible = true;
        probe.DirectNamed = true;
        probe.HasAlternative = false;
        probe.CanActNow = false;
        probe.RouteSteps = steps;
        probe.WalkOnly = false;
        probe.X = pick.x;
        probe.Y = pick.y;
        probe.Prefix = "바닥 청소 접근";
        probe.TargetLabel = $"바닥 청소 ({pick.x},{pick.y})";
        probe.TargetKey = $"clear_floor:{pick.x},{pick.y}";
        probe.RouteWhy = steps < 0 ? why : "";
        return probe;
    }
}
