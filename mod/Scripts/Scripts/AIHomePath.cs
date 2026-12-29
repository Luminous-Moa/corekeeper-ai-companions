// AIHomePath — 모드성능 S3 (설계 2026-11-23 2-B C, 4-2, 4-4, Q4 (a) "물러나기 길은 늘 정확하게"): this member's home distance
// maps (Core/AIHomeMap) toward its retreat point (AIBaseInside.RetreatPoint), on its own walk knowledge (AIHomeCost.Map), kept by the
// shared path worker (AIPathWorker below) in the frame budget, and read by the flight (CombatScriptSkill.PlanFlight) and the
// retreat action (RetreatSkill) instead of a whole walk-only AITunnel.Plan to a point 115~180 tiles away in their frame.
//   - 검수 2 M1 (HEAD 결정): two maps (Core/AIHomeSlots) — the far map toward the far origin (AIBaseInside.FarRetreatPoint: not where
//     the member stands; every retreat from outside the base's reach window) and a small near map toward any other point (the
//     base's entrance a member near it walks to). Both built ahead of time: at join and every OriginSeconds out of a fight the
//     worker reads both points again (a base or core that changed); a new origin is built beside the warm map and swapped in when
//     complete — a warm map is never dropped in place. An ask for a point no map has gets a near map begun (the far one stays)
//   - kept: the cells the walk map changed are repaired in place (sliced: AIHomeMap.Step, 검수 2 H1); 검수 2 M2: every member's
//     changes go into one shared list each member's maps read too (a wall member B placed is known to A's maps, read from A's own
//     cost); another world drops them; a reloaded walk map or a member left behind the shared list rebuilds them beside; every
//     RefreshSeconds (out of a fight) fresh builds replace them (what no walk-map change tells: a wall out of view, a door's rule)
//   - a leg read from a map is checked tile by tile as the old search would read them now (AIHomeCost.Live: in view the tile,
//     its objects and doors); a shut tile is read again by the worker (repaired) and this ask waits (4-4). An ask never repairs
//     (a repair's subtree can be large): it answers from the map as the worker left it, at most a frame behind the walk map
//   - 검수 2 L2: no "unreachable" while changes wait (the walk map's, the shared list's, shut leg tiles, a repair): it waits
//   - a fight (or an ask within CombatAskSeconds) puts this member's work in the combat lane (first, may borrow the
//     preparations' share); an ask runs up to QueryWork units on the spot first (a small repair, a near point)
// Lines: HOME-MAP (a build done: tiles, KB, work, frames, lane), the PATH 30 s line (AIPerf) with the asks' outcomes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static class AIHomePath
{
    public const float RefreshSeconds = 60f, CombatAskSeconds = 5f, FailPauseSeconds = 10f, OriginSeconds = 5f;
    public const int StepUnits = 64, QueryWork = 1024, SharedMax = 16384;

    internal sealed class State
    {
        public string World; public int TravelGen = int.MinValue; public long SharedSeq;
        public AIHomeSlots Slots;
        public AITileReader Reader;
        public float AskAt = -99f, NextRefresh, NextOrigin, BeganAt, FailedAt = -99f;
        public int BeganFrame, BuildFrames; public double BuildMs; public bool BuiltSaid = true, CombatLane; public string BeganWhy = "";
        public int SwapsSaid;
        public readonly List<int2> Changes = new List<int2>(), Deferred = new List<int2>();   // Deferred: leg tiles an ask found shut (repaired by the worker)
        public Func<int, int, int> Cost;
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.HomePath);

    // 검수 2 M2: every member's observed walk-map changes, read by every member's maps (each from its own cost); a world of its own
    private static readonly List<int2> _shared = new List<int2>();
    private static long _sharedBase; private static string _sharedWorld;
    private static long SharedHead => _sharedBase + _shared.Count;
    private static void SharedSync()
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (_sharedWorld != w) { _sharedWorld = w; _sharedBase += _shared.Count; _shared.Clear(); }
        if (_shared.Count > SharedMax) { int drop = _shared.Count - SharedMax / 2; _shared.RemoveRange(0, drop); _sharedBase += drop; }
    }

    // the PATH line's tail (every member): asks and their outcomes, builds, repairs
    private static int _ready, _wait, _unreach, _stale, _exact, _builds, _moved, _refresh, _repairs, _fails, _shares;
    private static double _queryMax, _queryMs;
    internal static void CountExact() => _exact++;
    internal static string TailAndReset()
    {
        long tiles = 0, kb = 0, farKb = 0, nearKb = 0; int maps = 0, members = 0;
        foreach (var a in AIAgent.All)
            if (a.Peek<State>(AISlot.HomePath) is State s && s.Slots != null)
            {
                members++;
                if (s.Slots.Far.Map != null) { maps++; tiles += s.Slots.Far.Map.Tiles; }
                if (s.Slots.Near.Map != null) maps++;
                kb += s.Slots.Bytes >> 10; farKb += s.Slots.FarBytes >> 10; nearKb += s.Slots.NearBytes >> 10;
            }
        string t = $"home asks ready={_ready} wait={_wait} unreach={_unreach} stale={_stale} exact={_exact} askMs={_queryMs:F1} askMax={_queryMax:F2} builds={_builds} moved={_moved} refresh={_refresh} repairs={_repairs} shared={_shares} fails={_fails} maps={maps} tiles={tiles} kb={kb} farKb={farKb} nearKb={nearKb} perMemberKb={(members == 0 ? 0 : kb / members)}";
        _ready = _wait = _unreach = _stale = _exact = _builds = _moved = _refresh = _repairs = _fails = _shares = 0; _queryMax = _queryMs = 0;
        return t;
    }

    // ---- the member's state
    // the world and the cost reader (an ask and the worker)
    private static void SyncWorld(State s, World server)
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (s.World != world)
        {
            s.World = world; s.Slots = null; s.TravelGen = int.MinValue; s.Deferred.Clear();
            SharedSync(); s.SharedSeq = SharedHead;
        }
        s.Reader = new AITileReader(server);
        if (s.Cost == null) s.Cost = (x, y) => AIHomeCost.Map(new int2(x, y));
        if (s.Slots == null)
        {
            s.Slots = new AIHomeSlots(s.Cost);
            // 검수 2 L3: the walk map's changes before the first map are no change of it (it reads every cost fresh): its generation now,
            // so the first take is not "reloaded" (which rebuilt a map a first ask had just begun)
            s.Changes.Clear(); AITravel.TakeHomeChanges(ref s.TravelGen, s.Changes); s.Changes.Clear();
        }
    }
    // the worker only: the walk map's changes (this member's into the shared list too), the shared list's, and the tiles asks found
    // shut — told to every map (TileChanged only queues them: the repair runs in Step's units, 검수 2 H1)
    private static void Sync(State s, World server)
    {
        SyncWorld(s, server);
        var sl = s.Slots;
        if (s.Deferred.Count > 0)
        {
            foreach (var t in s.Deferred) if (sl.TileChanged(t.x, t.y)) _repairs++;
            s.Deferred.Clear();
        }
        s.Changes.Clear();
        SharedSync();
        if (!AITravel.TakeHomeChanges(ref s.TravelGen, s.Changes)) { Rebuild(s, "walk map reloaded"); }
        else foreach (var t in s.Changes) _shared.Add(t);
        if (s.SharedSeq < _sharedBase) { Rebuild(s, "shared changes overflowed"); s.SharedSeq = _sharedBase; }
        for (long q = s.SharedSeq; q < SharedHead; q++)
        {
            var t = _shared[(int)(q - _sharedBase)];
            if (sl.TileChanged(t.x, t.y)) { _repairs++; _shares++; }
        }
        s.SharedSeq = SharedHead;
    }
    // every map built again beside the warm one (never dropped in place)
    private static void Rebuild(State s, string why)
    {
        if (s.Slots == null || !s.Slots.Far.HasSource && !s.Slots.Near.HasSource) return;
        s.Slots.Rebuild(why); Began(s, why);
    }
    private static void Began(State s, string why)
    {
        float now = Time.realtimeSinceStartup;
        s.BeganAt = now; s.BeganFrame = Time.frameCount; s.BuildFrames = 0; s.BuildMs = 0; s.BuiltSaid = false; s.BeganWhy = why;
        _builds++; if (why == "moved") _moved++;
    }
    private static bool InCombat(float now, State s) => AIBrain.InCombatNow || AIBrain.CombatModeOn || now - s.AskAt < CombatAskSeconds;

    // the worker: does this member have home map work, and in which lane
    internal static bool HasWork(float now, out bool combat)
    {
        var s = S; combat = InCombat(now, s);
        if (now - s.FailedAt < FailPauseSeconds) return false;
        if (s.World != (AIPlayerSpikeMod.WorldId ?? "") || s.Slots == null || !s.Slots.Far.HasSource) return true;
        if (!s.Slots.Idle || s.Deferred.Count > 0 || AITravel.HomeChangesWaiting || s.SharedSeq < SharedHead) return true;
        return !combat && (now >= s.NextRefresh || now >= s.NextOrigin);
    }

    // the worker's slice for this member: up to allowMs of building / repairing; the ms it took
    internal static double Work(World server, Entity player, double allowMs, bool combat)
    {
        var s = S; float now = Time.realtimeSinceStartup;
        var sw = Stopwatch.StartNew();
        try
        {
            using (AIFrameProf.S("home.sync")) Sync(s, server);   // 모드성능2 R0 (design-2.md R4-0): the worker's slice in parts
            var sl = s.Slots;
            // the far origin at join, and every OriginSeconds out of a fight both points again (a base or core that changed: built
            // beside, swapped when complete; the near one ahead when the member's point is not the far one)
            if (player != Entity.Null && (!sl.Far.HasSource || !combat && now >= s.NextOrigin))
            using (AIFrameProf.S("home.origin"))
            {
                s.NextOrigin = now + OriginSeconds;
                int2 far = AIBaseInside.FarRetreatPoint(server);
                bool first = !sl.Far.HasSource, moved = sl.Far.HasSource && !sl.Far.MapFor((far.x, far.y)) && !sl.Far.FreshFor((far.x, far.y));
                sl.SetFar((far.x, far.y), first ? "first" : "moved");
                if (first || moved) { Began(s, first ? "first" : "moved"); if (first) s.NextRefresh = now + RefreshSeconds; }
                int2 rp = AIBaseInside.RetreatPoint(server, player, out _, out _);
                var meT = AIEdge.StandTile(server, AIBody.Pos(server, player));
                if (!math.all(rp == far) && sl.For((meT.x, meT.y), (rp.x, rp.y), out _) == null) sl.SetNear((rp.x, rp.y), "ahead");
            }
            // the fresh builds (out of a fight)
            if (!combat && now >= s.NextRefresh && sl.Idle) { s.NextRefresh = now + RefreshSeconds; sl.Rebuild("refresh"); _refresh++; }
            s.CombatLane |= combat;
            using (AIFrameProf.S("home.step"))
                while (sw.Elapsed.TotalMilliseconds < allowMs)
                    if (sl.Step(StepUnits)) break;
            double ms = sw.Elapsed.TotalMilliseconds;
            if (!s.BuiltSaid) { s.BuildMs += ms; s.BuildFrames++; }
            if (!s.BuiltSaid && sl.Idle && sl.Far.Map != null)
            {
                s.BuiltSaid = true;
                var m = sl.Far.Map;
                AIPlayerSpikeMod.Log($"HOME-MAP built far=({m.Source.x},{m.Source.y}) near={(sl.Near.HasSource ? $"({sl.Near.Source.x},{sl.Near.Source.y})" : "-")} why={s.BeganWhy} tiles={m.Tiles} nearTiles={sl.Near.Map?.Tiles ?? 0} blocks={m.Blocks} kb={sl.Bytes >> 10} farKb={sl.FarBytes >> 10} nearKb={sl.NearBytes >> 10} pops={m.Pops} reads={m.CostReads} repairWork={m.RepairWork} ms={s.BuildMs:F1} frames={s.BuildFrames} after={now - s.BeganAt:F2}s swaps={sl.Swaps} lane={(s.CombatLane ? "combat" : "bg")}{(m.Capped ? " capped" : "")}");
                s.CombatLane = false;
            }
            return ms;
        }
        catch (Exception e)
        {
            _fails++; s.FailedAt = now; s.Slots = null; s.TravelGen = int.MinValue;
            AIPlayerSpikeMod.LogError($"home map: build failed (paused {FailPauseSeconds:F0} s, then built again)", e);
            return sw.Elapsed.TotalMilliseconds;
        }
    }

    // ---- the ask
    internal enum Kind { Ready, Unreachable, Capped, Wait }
    internal struct Leg
    {
        public Kind Kind; public List<(int x, int y)> Way; public int Total; public bool Reached; public string Why; public double Ms;
        public string Word => Kind == Kind.Ready ? "ready" : Kind == Kind.Unreachable ? "unreach" : Kind == Kind.Capped ? "capped" : "wait";
    }
    public const string CappedWhy = "이번 검색 예산 안에 열린 길을 찾지 못함(탐색 상한, 길 없음은 미확정)";   // the walk-only plan's capped reason (AITunnel)
    // changes not yet told to the maps (검수 2 L2: no final "unreachable" while any waits)
    private static bool ChangesWaiting(State s) => AITravel.HomeChangesWaiting || s.Deferred.Count > 0 || s.SharedSeq < SharedHead;
    // The first maxTiles tiles of the open known way from me to the retreat point rp (me not in it) — the whole walk-only
    // search's way cost — or why not. pos / blocked: where I stand and this frame's objects in view (the leg check).
    internal static Leg Ask(World server, int2 me, int2 rp, int maxTiles, float3 pos, HashSet<int2> blocked)
    {
        var s = S; float now = Time.realtimeSinceStartup;
        var sw = Stopwatch.StartNew();
        var r = new Leg { Kind = Kind.Wait, Way = new List<(int x, int y)>(), Total = AIHomeMap.None };
        try
        {
            s.AskAt = now;
            if (now - s.FailedAt < FailPauseSeconds) { r.Why = "집 거리 지도 다시 만들기 전(실패 뒤 쉼)"; return r; }
            SyncWorld(s, server);
            bool hadNear = s.Slots.Near.HasSource || s.Slots.Near.Fresh != null;
            var map = s.Slots.Ask((me.x, me.y), (rp.x, rp.y), out bool far);
            if (!far && !hadNear) Began(s, "ask");
            if (!map.Idle) map.Step(QueryWork);
            var a = map.Leg((me.x, me.y), maxTiles, r.Way, out int total, out r.Reached);
            if ((a == AIHomeMap.Answer.Unreachable || a == AIHomeMap.Answer.Capped) && ChangesWaiting(s)) a = AIHomeMap.Answer.NotReady;   // 검수 2 L2
            if (a == AIHomeMap.Answer.Capped && !far) a = AIHomeMap.Answer.NotReady;   // (a near map is small: beyond it is no answer)
            switch (a)
            {
                case AIHomeMap.Answer.Ready:
                    foreach (var t in r.Way)
                    {
                        var p = new int2(t.x, t.y);
                        if (AIHomeCost.Live(server, s.Reader, p, pos, blocked) >= 0) continue;
                        // shut now (an object in view, a wall out of view): the worker reads the tile again next frame (the map is
                        // repaired where its own reading changed); this ask waits (the walk map's next observation repairs the rest)
                        if (s.Deferred.Count < 64) s.Deferred.Add(p);
                        _stale++; r.Way.Clear(); r.Reached = false;
                        r.Why = $"집 거리 지도의 다리 칸 ({p.x},{p.y})이 지금 막힘";
                        return r;
                    }
                    _ready++; r.Kind = Kind.Ready; r.Total = total; return r;
                case AIHomeMap.Answer.Unreachable:
                    _unreach++; r.Kind = Kind.Unreachable; r.Why = "열린 아는 길 없음"; return r;
                case AIHomeMap.Answer.Capped:
                    _unreach++; r.Kind = Kind.Capped; r.Why = CappedWhy; return r;
                default:
                    r.Why = $"집 거리 지도 준비 중({(far ? "먼" : "가까운")} 지도, {s.BeganWhy}, {Time.frameCount - s.BeganFrame}프레임째{(map.Repairing ? ", 고치는 중" : "")})"; return r;
            }
        }
        catch (Exception e)
        {
            _fails++; s.FailedAt = now; s.Slots = null; s.TravelGen = int.MinValue;
            AIPlayerSpikeMod.LogError($"home map: ask failed (paused {FailPauseSeconds:F0} s)", e);
            r.Kind = Kind.Wait; r.Way.Clear(); r.Why = "집 거리 지도 실패"; return r;
        }
        finally
        {
            r.Ms = sw.Elapsed.TotalMilliseconds;
            _queryMs += r.Ms; if (r.Ms > _queryMax) _queryMax = r.Ms;
            if (r.Kind == Kind.Wait) _wait++;
        }
    }
    // Returns an O(1) finalized graph-distance reader to the retreat point when the home map leg is ready.
    internal static Func<int, int, int> DistReader(int2 me, int2 rp, in Leg home, out int startTotal)
    {
        startTotal = AIHomeMap.None;
        if (home.Kind != Kind.Ready || home.Total == AIHomeMap.None) return null;
        var s = S;
        if (s.Slots == null || s.World != (AIPlayerSpikeMod.WorldId ?? "")) return null;
        var m = s.Slots.For((me.x, me.y), (rp.x, rp.y), out _);
        if (m == null || !m.HasSource) return null;
        int front = m.Frontier;
        startTotal = home.Total;
        return (x, y) => { int d = m.DistAt(x, y); return d != AIHomeMap.None && d <= front ? d : AIHomeMap.None; };
    }

    // the map answers this tile now (no work on the spot): the flight's upgrade check, every frame while it waits
    internal static bool ReadyFor(int2 me, int2 rp)
    {
        var s = S;
        if (s.Slots == null || s.World != (AIPlayerSpikeMod.WorldId ?? "")) return false;
        var m = s.Slots.For((me.x, me.y), (rp.x, rp.y), out _);
        return m != null && m.Leg((me.x, me.y), 1, null, out _, out _) == AIHomeMap.Answer.Ready;
    }
    // crossfill2 검수5 M2: the way ReadyFor answers (no work on the spot, as ReadyFor; the walk checks its leg live when it asks) — its first
    // maxTiles tiles (me not in it) and the whole way's cost (open tile 1, door tile 2); null: not ready
    internal static List<(int x, int y)> ReadyWay(int2 me, int2 rp, int maxTiles, out int total, out bool reached)
    {
        total = 0; reached = false;
        var s = S;
        if (s.Slots == null || s.World != (AIPlayerSpikeMod.WorldId ?? "")) return null;
        var m = s.Slots.For((me.x, me.y), (rp.x, rp.y), out _);
        var way = new List<(int x, int y)>();
        return m != null && m.Leg((me.x, me.y), maxTiles, way, out total, out reached) == AIHomeMap.Answer.Ready ? way : null;
    }
}

// 모드성능 S3 (설계 4-2 3, 5-1): the shared path worker — once a frame, before the members' ticks, the members' home map work in
// lanes (AIPathLanes): the combat lane first (it may borrow the preparations' share of the frame: AIPrepQueue.Borrow), then the
// background lane in what is left of Path(T). Timed as the frame profiler's top section "path".
// 모드성능 S5 (설계 5-1): the body's route searches (AIBodyPlans) too — a member in a fight in the combat lane (before its home map
// work), the others in the walk lane (after the combat lane, before the background home maps).
internal static class AIPathWorker
{
    private static readonly AIPathLanes Lanes = new AIPathLanes();
    internal static readonly AIPathWindow Window = new AIPathWindow();
    private static readonly bool[] _waited = new bool[AIPathLanes.LaneCount];
    private struct Work { public AIAgent A; public bool Body, Far, Dest; }
    private static readonly List<Work> _combat = new List<Work>(), _walk = new List<Work>(), _bg = new List<Work>();

    internal static void Frame(World server)
    {
        int frame = Time.frameCount; float now = Time.realtimeSinceStartup;
        double T = AIFrameProf.Period.MedianMs;
        Lanes.BeginFrame(frame, AIPrepBudget.Path(T), AIBrain.PreparationBudgetMs);
        for (int i = 0; i < _waited.Length; i++) _waited[i] = false;
        _combat.Clear(); _walk.Clear(); _bg.Clear();
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            using (AIAgent.Enter(a))
            {
                try { if (AIBodyPlans.HasWork(out bool bc)) (bc ? _combat : _walk).Add(new Work { A = a, Body = true }); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("path worker: body work check failed", e); }
                try { if (AIHomePath.HasWork(now, out bool combat)) (combat ? _combat : _bg).Add(new Work { A = a }); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("path worker: work check failed", e); }
                // the search for a far edge of the seen map (AIFarExplore), in the background whatever the member does
                try { if (AIFarExplore.HasWork(server, AIPlayerSpikeMod.ServerPlayerOf(a), now)) _bg.Add(new Work { A = a, Far = true }); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("path worker: far search check failed", e); }
                try { if (AIDestGlobalPath.HasWork(server, AIPlayerSpikeMod.ServerPlayerOf(a), now)) _bg.Add(new Work { A = a, Dest = true }); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("path worker: dest global search check failed", e); }
            }
        }
        bool over = false;
        Run(AIPathLane.Combat, _combat, server, ref over);
        Run(AIPathLane.Walk, _walk, server, ref over);
        Run(AIPathLane.Background, _bg, server, ref over);
        AIBrain.PrepBorrow(frame, Lanes.Borrowed);
        Window.Frame(Lanes, _waited, over);
    }

    private static void Run(AIPathLane lane, List<Work> jobs, World server, ref bool over)
    {
        if (jobs.Count == 0) return;
        int first = Lanes.FirstOf(lane, jobs.Count);
        for (int k = 0; k < jobs.Count; k++)
        {
            double allow = Lanes.Allow(lane);
            if (allow <= 0) { _waited[(int)lane] = true; return; }
            var w = jobs[(first + k) % jobs.Count];
            double share = allow / (jobs.Count - k);
            double ms;
            using (AIAgent.Enter(w.A))
            {
                if (w.Body) ms = AIBodyPlans.Work(share);
                else if (w.Far) ms = AIFarExplore.Work(share);
                else if (w.Dest) ms = AIDestGlobalPath.Work(share);
                else ms = AIHomePath.Work(server, AIPlayerSpikeMod.ServerPlayerOf(w.A), share, lane == AIPathLane.Combat);
            }
            Lanes.Used(lane, ms);
            if (ms > share + 0.5) over = true;
        }
    }
}
