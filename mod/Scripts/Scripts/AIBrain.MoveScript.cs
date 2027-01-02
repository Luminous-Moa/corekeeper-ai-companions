// AIBrain — the move / exploration rules' wiring (이동·탐험 스크립트 설계 2026-11-13, 4장; 커밋 4: the exploration step; the
// rules and their numbers are Core/AIMoveRun.cs and Core/AIMoveScript.cs). The third area of the step scripts' table
// (AIBrain.StepScript.cs _stepAreas: gather, craft, move).
// Exploration, movement, following and destination approaches share the same pick and recheck path.
// What the rules change while they are in charge (MoveScriptInCharge):
//  - the goal's choices all stay direct and an open gather/move list is closed (설계 4-4; KeepGoalDirect in the table);
//  - a run that enters a room stands for its exit answer instead of walking in and around (AITravel.cs BeginWander);
//  - the walking exits get their verdict here from the same look (AITravel.Judge), with the values the build filled
//    (AITravel.FillExitValues: the way in, the exit's own record, the rooms it leads into).
// Lines: "DECISION #n SCRIPT rule=M-… … area=move", "SCRIPT-REPLAN … area=move", "SCRIPT-STATS … area=move" (area= last).
// 커밋 5 (설계 2-5): goto · home · the grave too (MoveStepRules.Owns). For those steps the rows of the destination walks carry
// their plan (the cached PlanC of the build: tiles, walls, the base edge walls it opens, for the edge way what it saves and
// whose walls they are), the base keeping's repair / pickup rows their tiles, and the facts the destination, the body's side of
// the base plan, the wall blocks in the bag and which opened edge walls are open now. The map verdict's digs are built for
// these steps when no walk to the destination is offered (MoveScriptDestDigs → AIBrain.Candidates.Explore.cs). After a
// grave's recovery the step waits for one bag sort (MoveScriptGraveTidyHolds ← AIGrave.GoalDone; BagTidySkill below).
// Lines added: "SCRIPT move edge #n: … area=move", "SCRIPT move grave tidy: … area=move".
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public bool _msProgressing;
        public int _msProgressingGoalRev;
    }

    public const float MoveScriptHeartbeatSeconds = 5f;   // a running action is looked at again at least this often (as the gather script's)
    private sealed class MoveScriptRun : WalkingPickRun<MoveRunState>
    {
        public MoveScriptRun() : base(MovePickWords) { }
        public int GoalRev = -1;
        public int SuppressAfterBuildRev = -1;
        public int DecidedFollowRev = -1;
        public bool FollowBlocked;
        public AICandidate Pick; public MoveRunPick Decision; public MoveRow Row; public bool Pending;
        public float Standing, LastFrame = -1f, LastStats = -1f; public int UpperCalls;
        public int CombatN = -1;   // the combat mode count (AICombatChoices.N) at the last pick: a fight since then is time away
        public WalkEnd Handover;   // a SideNone halt no move state took (no move goal then, or the goal changed): the next state takes it over while its run stands
        // 커밋 5 바꿈 2: the goal revision a bag sort after the grave is owed for (from when) / was done for; 바꿈 1: the frame's look at the opened edge walls
        public int TidyRev = -1, TidyDoneRev = -1; public float TidyAt;
        public bool DigTrackInit; public int2 DigStartTile; public int DigWallsMined;
        public int ConsecutiveErrors; public bool ErrorReported;
        public bool ApproachNoCloser; public float ApproachElapsed, ApproachBestDist, ApproachDistNow; public string ApproachTargetKey = "";
        public float NotifiedHostStillSince = -1f;
        public bool PeerGraveWaiting;
        public bool ExploreNoTarget;
        public int2 ExploreNoTargetTile;
        public int ExploreNoTargetMapRev, ExploreNoTargetEdgeVer, ExploreNoTargetMineDmg;
        public bool PendingContDetourSwitch, NeedObserveAfterHoe, LastFledDetourUsed, PushEntered;
        public int LastFledDetourSpotId = -1, LastFledPlainSteps, LastFledDetourSteps, LastFledDetourWalls;
        public World HoeWorld;
        public bool LastBlindWaiting;
        public string DestFarBestKey = "";
        public int DestFarBestLeft = -1;
        public readonly Dictionary<int, float> GraveWakeAt = new Dictionary<int, float>();
        // (the host doors seen are no longer kept here: HostDoorBook _hostDoors below, per character apart from this run — 호스트 문 채집)
    }

    // Reads whether the player can dig walls (reusing AIBody.PlannedMiningTool) and its gross mining damage.
    internal static void ReadExploreDigCapability(World server, Entity player, out bool canDig, out int mineDmg)
    {
        canDig = false;
        mineDmg = 0;
        if (server == null || !server.IsCreated || !server.EntityManager.Exists(player)) return;
        canDig = AIBody.PlannedMiningTool(server, player, wall: true, out _, out ObjectID id, out int variation, out _, out bool broken, out int lasting);
        if (!canDig) return;
        int toolBonus = 0;
        if (id != ObjectID.None && !broken)
            AIMiningData.ItemMiningData(server, id, variation, out toolBonus, out _, out _);
        mineDmg = AIHandCapabilities.Gross(AIMiningData.Bare, toolBonus, lasting);
    }

    internal static void RecordExploreNoTarget(World server, Entity player)
    {
        var run = MsRun;
        var me = AIBody.TileOf(AIBody.Pos(server, player));
        ReadExploreDigCapability(server, player, out _, out int mineDmg);
        run.ExploreNoTarget = true;
        run.ExploreNoTargetTile = me;
        run.ExploreNoTargetMapRev = AITravel.MapRev;
        run.ExploreNoTargetEdgeVer = AIEdge.PlanMutationVer;
        run.ExploreNoTargetMineDmg = mineDmg;
    }

    // an end to walk to was found
    internal static void ClearExploreNoTarget() { if (_msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)) run.ExploreNoTarget = false; }

    internal static bool IsRecentExploreNoTargetStillValid(int2 me, int mapRev, int edgeVer, int maxMineDmg)
    {
        if (!_msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) || !run.ExploreNoTarget) return false;
        return ExploreCanDoRules.IsRecentNoTargetValid(
            true,
            run.ExploreNoTargetTile.x, run.ExploreNoTargetTile.y,
            run.ExploreNoTargetMapRev, run.ExploreNoTargetEdgeVer, run.ExploreNoTargetMineDmg,
            me.x, me.y, mapRev, edgeVer, maxMineDmg);
    }
    // per character (member id); not part of the recorded brain state (like the gather script's runs)
    private static readonly Dictionary<string, MoveScriptRun> _msRuns = new Dictionary<string, MoveScriptRun>(StringComparer.Ordinal);
    // the combat script's Released, whatever the goal: a flight and an 'all killed' end go into the member's failure memory (its Fled records: AIWayLayer.Memory.NoteFled)
    private static readonly bool _msFightSpots = MoveScriptListen();
    private static bool MoveScriptListen() { AICombatEvents.Released += MoveScriptFightReleased; return true; }
    // the combat script's Taken / Released: the frame hook does not run while it holds the fight (AIBrain.Loop.cs) — the way layer
    // listens (AIWayLayer: one hold per member) and tells the rules they are away by its events (MoveScriptAway)
    private static readonly bool _msWayLayer = AIWayLayer.Listen();
    internal static void MoveScriptAway(string member, float now)
    {
        AIWarpRuntime.Away(member, now);
        DestApproachAway(member);
        if (_msRuns.TryGetValue(member ?? "", out var m))
        {
            m.PeerGraveWaiting = false;
            if (m.St != null) m.St.AwayAt(now);
        }
    }
    // A TravelSkill halt, the moment it halts (AIWayLayer.Ended): held by the rules of the member's move goal now (in charge or
    // away). Not now a move goal, or the goal's state not made yet: a SideNone is kept as the member's hand-over (the latest one),
    // which the next move state takes over while that run still stands (MsState)
    internal static void MoveScriptTake(WalkEnd e)
    {
        if (e == null || string.IsNullOrEmpty(e.Member)) return;
        if (!_msRuns.TryGetValue(e.Member, out var run)) _msRuns[e.Member] = run = new MoveScriptRun();
        if (MoveScriptGoal && run.St != null && run.GoalRev == AIGoals.GoalRevision)
            foreach (var over in run.St.Take(e, e.Time, MoveRunParams.For(e.Member))) AIPlayerSpikeMod.Log($"SCRIPT move end dropped (over {MoveRunParams.For(e.Member).HeldEndMax} held) {over.Halt} {over.HaltId} area=move");
        else if (e.Halt == MoveHalt.SideNone) run.Handover = e;
    }
    // Returns the active destination coordinates and commit key when the move script owns this destination run.
    internal static (int x, int y, string key)? MoveScriptDestInfo(string runKey)
    {
        if (MoveScriptGoal && !string.IsNullOrEmpty(runKey)
            && _msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null
            && r.GoalRev == AIGoals.GoalRevision
            && r.St.TryGetDestInfo(runKey, out int x, out int y, out string key))
            return (x, y, key);
        return null;
    }
    private static void MoveScriptFightReleased(CombatReleased r)
    {
        try { AIWayLayer.Memory.NoteFled(r); } catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: fled place note failed", e); }
        try { AIFarExplore.NoteFled(r); } catch (Exception e) { AIPlayerSpikeMod.LogError("far exploration: flight note failed", e); }
    }
    private static MoveScriptRun MsRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_msRuns.TryGetValue(id, out var r)) _msRuns[id] = r = new MoveScriptRun();
            return r;
        }
    }
    // the far exploration has something new for the move rules (AIFarExplore): they look now
    internal static void MoveScriptWake(string why)
    {
        if (!MoveScriptInCharge) return;
        _needCall = true; _needReason = "이동탐험 스크립트: " + why; _retryAt = 0f; _lastCallStart = -999f;
    }
    // the step is one the move rules own (커밋 4: the exploration step; 커밋 5: goto · home · the grave)
    internal static bool MoveScriptGoal => Goal.IsReal && (MoveStepRules.It.Owns(Goal.kind) || DestApproachOn);
    internal static bool MoveScriptInCharge => MoveScriptGoal && !AICombatChoices.On && !S._inCombat && !AITestControl.Held;
    // the rules' last decision for this goal: nothing left to pick, near or far
    internal static bool MoveScriptNothing => _msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.GoalRev == AIGoals.GoalRevision && r.Decision != null && r.Decision.Nothing;
    internal static bool IsMoveScriptActivelyProgressing()
    {
        if (!MoveScriptInCharge) return false;
        if (!_msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var m)) return false;
        if (m.GoalRev != AIGoals.GoalRevision || m.Decision == null || m.Decision.Nothing) return false;
        return !MoveRunState.IsStallOrWaitRule(m.Decision.Rule)
            || (m.Decision.Rule == "M-기다림" && m.LastBlindWaiting);
    }
    internal static bool PeekMoveScriptProgressing()
    {
        var cur = AIAgent.Cur;
        var bs = cur != null && cur.Slots != null && AISlot.Brain < cur.Slots.Length ? cur.Slots[AISlot.Brain] as State : null;
        return bs != null && bs._msProgressing && bs._msProgressingGoalRev == AIGoals.PeekGoalRevision(cur);
    }
    internal static bool MoveScriptPeerGraveWaiting => MoveScriptInCharge
        && _msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r)
        && r.GoalRev == AIGoals.GoalRevision
        && r.PeerGraveWaiting;
    internal static bool? AppliedFollowBlocked => Goal.kind == GoalKind.Follow
        && _msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && run.DecidedFollowRev == AIGoals.GoalRevision
        ? run.FollowBlocked : (bool?)null;
    internal static bool MoveScriptRowExcluded(string key, float now)
        => !string.IsNullOrEmpty(key)
            && _msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)
            && run.St != null && run.GoalRev == AIGoals.GoalRevision
            && run.St.Excluded(key, now);
    // 커밋 5 (설계 2-0): the rules want a way out (their PreferDig — the gather script's GatherScriptWayOut form)
    internal static bool MoveScriptWayOut => MoveScriptInCharge && _msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && r.GoalRev == AIGoals.GoalRevision && r.St.PreferDig;
    // 커밋 5 (설계 2-0): the build makes the map verdict's digs for a goto / home / grave step with no walk to the destination
    // (a goal dig in the craft list) — MoveStepRules.DestDigs
    internal static bool MoveScriptDestDigs(List<AICandidate> lCraft, World server = null, Entity player = default) =>
        !DestApproachWalkOnly && MoveStepRules.DestDigs(MoveScriptInCharge, DestApproachOn ? GoalKind.Goto : Goal.kind,
            lCraft != null && lCraft.Exists(c => c.kind == "dig" && c.progress && c.exploreDig == 0 && !c.digOut
                && !c.digExplosive && (server == null || !IsAvoidZoneBlocked(server, player, c))),
            MoveScriptWayOut);

    internal static bool MoveScriptFollowVisibleCapped()
        => _msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run)
            && run.St != null && run.GoalRev == AIGoals.GoalRevision
            && run.St.FollowVisibleCapped(MoveRunParams.For(AIAgent.Cur?.Id));

    // Evaluates whether follow should open map-verdict dig choices when no direct follow, blocker, or destination walk is usable.
    internal static bool MoveScriptFollowDigs(World server, Entity player, float now, FollowHostState host,
        List<AICandidate> lFollow, List<AICandidate> lMine, List<AICandidate> lDig, List<AICandidate> lCraft, List<AICandidate> lOther,
        string curKey, Func<AICandidate, bool> doable)
    {
        bool runningFollow = host.Visible && AIBody.Current is FollowSkill fs && fs.Status == SkillStatus.Running && !string.IsNullOrEmpty(host.Key) && fs.Key == host.Key;
        _msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var mr);
        MoveRunState activeSt = mr != null && mr.St != null && mr.GoalRev == AIGoals.GoalRevision ? mr.St : null;
        bool visCapped = host.Visible && activeSt != null && activeSt.FollowVisibleCapped(MoveRunParams.For(AIAgent.Cur?.Id));
        bool hasUsableFollow = !visCapped && lFollow != null && lFollow.Exists(c =>
            c.kind == "follow" && c.progress && c.key == host.Key
            && (!AIWayLayer.Choices.WayLost(c.key) || (activeSt != null && activeSt.IsFollowWayLostReleased(c.key)))
            && (activeSt == null || !activeSt.Excluded(c.key, now)));
        bool hasUsableDestWalk = lFollow != null && lFollow.Exists(c =>
            c.kind == "dig" && c.progress && c.exploreDig == 0 && !c.digOut && !c.bossStand
            && MoveRunState.DestWalkKey(c.key) && c.key != curKey
            && !c.digExplosive
            && (doable == null || doable(c))
            && !AIWayLayer.Choices.WayLost(c.key)
            && (activeSt == null || !activeSt.Excluded(MoveRunState.ExKeyOf(c.kind, c.key, c.tile.x, c.tile.y), now))
            && !IsAvoidZoneBlocked(server, player, c));
        bool hasUsableBlocker = false;
        var blockers = S._pathBlockers;
        if (blockers != null && blockers.Count > 0)
        {
            foreach (var pool in new[] { lMine, lDig, lCraft, lOther })
            {
                if (pool == null) continue;
                foreach (var c in pool)
                {
                    if (c == null || !AIFieldChoices.BlockerKind(c.kind)) continue;
                    if (AIFieldChoices.BlockerIndex(blockers, c.tile.x, c.tile.y) <= 0) continue;
                    if (c.key == curKey) continue;
                    if (doable != null && !doable(c)) continue;
                    string exKey = MoveRunState.ExKeyOf(c.kind ?? "", c.key ?? "", c.tile.x, c.tile.y);
                    if (activeSt != null && activeSt.Excluded(exKey, now)) continue;
                    hasUsableBlocker = true;
                    break;
                }
                if (hasUsableBlocker) break;
            }
        }
        return MoveStepRules.FollowDigs(MoveScriptInCharge, Goal.kind, host.Known, host.Near,
            runningFollow, hasUsableFollow, hasUsableBlocker, hasUsableDestWalk, MoveScriptWayOut);
    }

    // 커밋 5 (바꿈 2, 사용자 결정 2026-11-14): AIGrave.GoalDone asks this when the grave is gone and the bag grew — true holds the
    // step's end for one bag sort (the rules pick M-무덤뒤정리, BagTidySkill). Not held: the rules not in charge of this step,
    // nothing to sort (the existing condition: AIInventoryBulk's sort_bag offered — fewer than 2 items outside the
    // hotbar is not), the sort done (or failed), or GraveTidyHoldSeconds passed.
    internal static bool MoveScriptGraveTidyHolds(World server, Entity player, out string wait)
    {
        wait = "";
        if (!MoveScriptInCharge || Goal.kind != GoalKind.Grave) return false;   // 검수 1 고치면 좋음 2: only while the rules decide (not in a fight, a list …)
        var run = MsRun; int rev = AIGoals.GoalRevision; float now = Time.realtimeSinceStartup;
        if (run.TidyDoneRev == rev) return false;
        if (run.TidyRev != rev)
        {
            bool want = false; string why = "";
            try { want = AIInventoryBulk.Moves(server, player, "bag", Entity.Null, sortOnly: true).Exists(m => m.mode == "sort_bag"); if (!want) why = AIInventoryBulk.Stale(server, player, new AIInventoryMove { mode = "sort_bag", fromEntity = player, toEntity = player }) ?? "정렬 선택지 없음"; }
            catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: grave tidy check failed", e); why = e.GetType().Name; }
            if (!want) { run.TidyDoneRev = rev; AIPlayerSpikeMod.Log($"SCRIPT move grave tidy: not sorted ({why}) — the step ends as before area=move"); return false; }
            run.TidyRev = rev; run.TidyAt = now; _needCall = true; _needReason = "이동탐험 스크립트: 무덤 회수 뒤 가방 정렬";
            AIPlayerSpikeMod.Log($"SCRIPT move grave tidy: the grave is recovered — one bag sort before the step ends (goal rev {rev}) area=move");
        }
        if (now - run.TidyAt > MoveRunParams.For(AIAgent.Cur.Id).GraveTidyHoldSeconds)
        {
            run.TidyDoneRev = rev;
            AIPlayerSpikeMod.Log($"SCRIPT move grave tidy: not done within {MoveRunParams.For(AIAgent.Cur.Id).GraveTidyHoldSeconds:F0}s — the step ends without it area=move");
            return false;
        }
        wait = "내 무덤 회수 끝 — 가방 정렬 한 번을 마치면 끝냄";
        return true;
    }
    private static bool MoveTidyOwed(MoveScriptRun run) => Goal.kind == GoalKind.Grave && run.TidyRev == AIGoals.GoalRevision && run.TidyDoneRev != AIGoals.GoalRevision;

    private static bool MoveDest(World server, Entity player, out int2 dest, out string label)
    {
        dest = default; label = "";
        try
        {
            if (DestApproachOn) return DestApproachDest(out dest, out label);
            if (Goal.kind == GoalKind.Home || (Goal.kind == GoalKind.Store && AIInventory.IsBaseWhere(Goal.where)))
            {
                dest = AIBase.BaseTile; label = "기지"; return true;
            }
            if (Goal.kind == GoalKind.Goto)
            {
                if (!AIPlaces.Parse(Goal.where, out var r, out _) || AIPlaceGoal.Resolve(server, player, r, out var t) != null || t == null) return false;
                dest = t.Center; label = t.Label; return true;
            }
            if (Goal.kind == GoalKind.Grave)
            {
                string w = AILifeGoalForm.Text(Goal.where);
                if (w == null || !AIPlaces.Parse(w, out var r, out _) || !r.HasTile) return false;
                dest = new int2(r.X, r.Y); label = $"내 무덤 ({r.X},{r.Y})"; return true;
            }
            if (Goal.kind == GoalKind.Hunt)
            {
                return AIBossHunt.TryTarget(out dest, out label);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: destination failed", e); }
        return false;
    }
    private static void MoveDestRow(World server, Entity player, MoveRunRow r, AICandidate c, Func<int2, ObjectID, bool> placed)
    {
        r.Dest = true;
        if (Goal.kind == GoalKind.Follow && !DestApproachOn) c.digAvoidFled = true;
        bool walkOnly = c.digWalkOnly || DestApproachWalkOnly;
        var plan = PlanC(server, player, c.tile, out _, walkOnly: walkOnly);
        if (plan == null) return;
        var way = !walkOnly && c.digAvoidExplosive ? PlanC(server, player, c.tile, out _, walkOnly: false, noExplosive: true) ?? plan : plan;
        AIWarpRuntime.SetDirectPlan(server, player, c.tile, r, way);
        r.Route = way.path;
        r.Way = AIWayLayer.Facts.FromPlan(way, Time.realtimeSinceStartup, placed);
        r.DestSteps = r.Way.HasValue ? r.Way.Value.KnownTiles : way.path.Count;
        r.DestWalls = r.Way.HasValue ? r.Way.Value.KnownWalls.Total : way.walls.Count;
        r.ViaDoor = MoveViaDoor(way);
        MoveOthersOn(way, r, placed);
        if (r.OthersWalls > 0) MoveOthersRound(server, player, r, c, way);
    }
    private static void MoveOthersOn(TunnelPlan way, MoveRunRow r, Func<int2, ObjectID, bool> placed)
    {
        if (way == null || placed == null) return;
        foreach (var w in way.walls)
            if (!way.breaks.ContainsKey(w.p) && placed(w.p, w.obj)) { if (r.OthersWalls++ == 0) r.OthersAt = $"({w.p.x},{w.p.y})"; }
    }

    private sealed class MoveRound { public float At; public int2 From; public TunnelPlan Plan; public string Why; }
    private static readonly Dictionary<string, MoveRound> _msRounds = new Dictionary<string, MoveRound>(StringComparer.Ordinal);
    private static void MoveOthersRound(World server, Entity player, MoveRunRow r, AICandidate c, TunnelPlan way)
    {
        var rd = MoveOthersRoundOf(server, player, c.tile, true);
        if (DigFillRules.KeepPlain(rd.Plan != null ? rd.Plan.TotalEst : -1, way.TotalEst, rd.Plan != null && rd.Plan.partial, way.partial)) return;
        if (rd.Plan == null) return;
        r.OthersRound = true; r.OthersWalls = 0; r.OthersAt = "";
        AIWarpRuntime.SetDirectPlan(server, player, c.tile, r, rd.Plan);
        r.Route = rd.Plan.path;
        r.Way = AIWayLayer.Facts.FromPlan(rd.Plan, Time.realtimeSinceStartup);
        r.DestSteps = r.Way.HasValue ? r.Way.Value.KnownTiles : rd.Plan.path.Count;
        r.DestWalls = r.Way.HasValue ? r.Way.Value.KnownWalls.Total : rd.Plan.walls.Count;
        r.ViaDoor = MoveViaDoor(rd.Plan);
        try { if (rd.Plan.RiskText(server) != "") r.Explosive = true; } catch { }
    }
    // the way to a tile with every wall someone else made closed, kept per character and tile (Why: the planner's reason)
    // planCKeep — a way past a base wall is kept while the body is within max(2, its tiles / 10), PlanC's rule (MoveStepRules.RoundKept)
    private static string MoveRoundKey(int2 tile) => (AIAgent.Cur.Id ?? "") + "|" + tile.x + "," + tile.y;
    private static bool MoveRoundKept(MoveRound rd, float now, int2 me, int2 tile, bool planCKeep)
        => rd != null && MoveStepRules.RoundKept(rd.Plan != null, now - rd.At, math.cmax(math.abs(rd.From - me)), rd.Plan != null ? rd.Plan.path.Count : 0, math.distance((float2)me, (float2)tile), planCKeep);
    private static MoveRound MoveOthersRoundOf(World server, Entity player, int2 tile, bool planCKeep = false)
    {
        float now = Time.realtimeSinceStartup; int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        string key = MoveRoundKey(tile);
        // 재검수 3 고치면 좋음 (the cost): a found way is kept 5 s / 2 tiles as before; no way (a closed base: the search spreads to
        // its cap) is kept 10 s and within max(6, an eighth of the distance) — PlanC's own rule for a no-way plan (AIBrain.Preparation.cs)
        bool keep = _msRounds.TryGetValue(key, out var rd) && MoveRoundKept(rd, now, me, tile, planCKeep);
        if (!keep)
        {
            var close = AIWayLayer.PlacedWallCloser(server, player);
            TunnelPlan rp; string rwhy;
            // 모드성능 S5 (설계 5-1 "결과가 올 때까지 앞 판정을 유지"): with a verdict already kept for this tile, the new one is searched on the
            // path worker and the kept one answers until it is there (a job begun more than 2 tiles away or 60 frames ago is dropped);
            // the first verdict for a tile is searched here as before (in the decision window)
            // 검수 3 M3: a verdict no longer kept answers while its new job runs for MoveRoundWaitSeconds more than its keep time (5 s found, 10 s
            // none: MoveStepRules.RoundKept) — older (a walking member whose new job is cancelled at each ask as it moves on), this tile's verdict is
            // searched here, now, as before S5 (PLAN-SYNC move.round)
            bool old = rd != null && now - rd.At > (rd.Plan != null ? 5f : 10f) + MoveRoundWaitSeconds;
            var tk = AIBodyPlans.Named("round:" + key);
            if (tk != null && (math.cmax(math.abs(tk.Start - me)) > 2 || tk.Changed || tk.WaitFrames > 60 || old && !tk.Done)) { AIBodyPlans.Cancel(tk); AIBodyPlans.SetNamed("round:" + key, null); tk = null; }
            if (rd != null && !old && tk == null)
            {
                var bp = AIBody.Pos(server, player);
                tk = AIBodyPlans.Begin("move.round", AITunnel.BeginBodyPlan(server, player, bp, tile, closeWall: close), me, tile);
                AIBodyPlans.SetNamed("round:" + key, tk);
            }
            if (rd != null && !old && !tk.Done) return rd;
            if (tk != null && tk.Done) { AIBodyPlans.SetNamed("round:" + key, null); rp = tk.Result; rwhy = tk.Reason; }
            else using (AIFrameProf.S("move.round")) rp = AITunnel.Plan(server, player, tile, out rwhy, closeWall: close);
            _msRounds[key] = rd = new MoveRound { At = now, From = me, Plan = rp, Why = rwhy };
            if (_msRounds.Count > 64) MoveRoundsClear();
        }
        return rd;
    }
    private const float MoveRoundWaitSeconds = 5f;
    private static void MoveRoundsClear() { _msRounds.Clear(); AIBodyPlans.DropNamedAll("round:"); }

    private sealed class MoveFledRound { public float At; public int2 From; public int MapRev; public TunnelPlan Plan; public string Why; }
    private const float MoveFledGuardBlockSeconds = 15f;
    private static readonly Dictionary<string, MoveFledRound> _msFledRounds = new Dictionary<string, MoveFledRound>(StringComparer.Ordinal);
    private static readonly Dictionary<string, (long sig, float until, int spotId)> _msFledGuardBlocked = new Dictionary<string, (long sig, float until, int spotId)>(StringComparer.Ordinal);
    private static readonly Dictionary<string, Dictionary<string, float>> _graveHazardCooldowns = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
    private static readonly int2[] GraveCardinals = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };

    internal static void MoveFledRoundsClear() { _msFledRounds.Clear(); _msFledGuardBlocked.Clear(); }

    private static string FledGuardBlockKey(string member, int2 tile) => (member ?? "") + "|" + tile.x + "," + tile.y;

    private static bool IsMoveFledGuardBlocked(string member, int2 tile, long fledSig, float now)
    {
        string k = FledGuardBlockKey(member, tile);
        if (!_msFledGuardBlocked.TryGetValue(k, out var b)) return false;
        if (b.sig == fledSig && now < b.until) return true;
        if (now >= b.until) _msFledGuardBlocked.Remove(k);
        return false;
    }

    internal static bool IsMoveFledGuardActive(int2 tile, long fledSig, float now)
        => IsMoveFledGuardBlocked(MbWho, tile, fledSig, now);

    internal static int MoveFledGuardSpotId(int2 tile)
        => _msFledGuardBlocked.TryGetValue(FledGuardBlockKey(MbWho, tile), out var guard) ? guard.spotId : -1;

    internal static void InvalidateMoveFledRound(int2 tile, bool guardCancelled = false, long fledSig = 0, float now = 0f, int spotId = -1)
    {
        string who = AIAgent.Cur?.Id ?? "";
        if (_msFledRounds.Count > 0)
        {
            string prefix = who + "|" + tile.x + "," + tile.y + "|";
            List<string> drop = null;
            foreach (var k in _msFledRounds.Keys)
            {
                if (!k.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (drop == null) drop = new List<string>();
                drop.Add(k);
            }
            if (drop != null)
                for (int i = 0; i < drop.Count; i++) _msFledRounds.Remove(drop[i]);
        }
        if (!guardCancelled) _msFledGuardBlocked.Remove(FledGuardBlockKey(who, tile));
        else
        {
            float t = now > 0f ? now : Time.realtimeSinceStartup;
            _msFledGuardBlocked[FledGuardBlockKey(who, tile)] = (fledSig, t + MoveFledGuardBlockSeconds, spotId);
        }
    }

    private static Dictionary<string, float> GraveHazardCooldownsOf(string member)
    {
        string id = member ?? "";
        if (!_graveHazardCooldowns.TryGetValue(id, out var map))
            _graveHazardCooldowns[id] = map = new Dictionary<string, float>(StringComparer.Ordinal);
        return map;
    }

    private static bool IsGraveHazardCooling(string member, string key, float now)
        => _graveHazardCooldowns.TryGetValue(member ?? "", out var map) && MoveScriptState.IsGraveHazardCooling(map, key, now);

    // Inspects an own grave tile and its walkable, unobstructed cardinal stands for floor hazards.
    private static void InspectOwnGraveHazard(World server, Entity player, int2 meTile, int2 graveTile,
        ref AITileReader tr, ref HashSet<int2> blockedInView,
        out bool graveTileHaz, out bool anyAdjHaz, out bool foundSafeStand, out int2 safeStand)
    {
        graveTileHaz = false;
        anyAdjHaz = false;
        foundSafeStand = false;
        safeStand = default;
        if (server == null || !server.IsCreated) { foundSafeStand = true; return; }
        if (tr == null) tr = new AITileReader(server);
        graveTileHaz = AIContinuousHazard.IsTileHazardous(server, tr, graveTile.x, graveTile.y);
        if (blockedInView == null)
        {
            try { blockedInView = AIObjects.BlockedInView(server, player, out _); }
            catch { blockedInView = new HashSet<int2>(); }
        }
        bool riding = AIGoals.RidingBoat?.Invoke(server, player) == true;
        var shut = AIEdge.ShutDoorsNear(server, graveTile, 1);
        int bestDist = int.MaxValue;
        for (int i = 0; i < GraveCardinals.Length; i++)
        {
            int2 nb = graveTile + GraveCardinals[i];
            if (riding ? AIGoals.WaterStand?.Invoke(tr, nb) != true || blockedInView.Contains(nb) : !AIEdge.StandOk(tr, nb, blockedInView, shut)) continue;
            if (AIContinuousHazard.IsTileHazardous(server, tr, nb.x, nb.y))
            {
                anyAdjHaz = true;
                continue;
            }
            int d = Math.Abs(nb.x - meTile.x) + Math.Abs(nb.y - meTile.y);
            if (!foundSafeStand || d < bestDist)
            {
                foundSafeStand = true;
                bestDist = d;
                safeStand = nb;
            }
        }
        if (!foundSafeStand && !graveTileHaz && meTile.x == graveTile.x && meTile.y == graveTile.y)
        {
            foundSafeStand = true;
            safeStand = graveTile;
        }
    }

    // Checks whether a detour path crosses any active LLM avoid zone (exempting headed graves).
    private static bool FledDetourCrossesAvoidZone(IReadOnlyList<AvoidZone> avoidZones, float3 livePos, int2 tile, IReadOnlyList<int2> path, bool headedGrave)
    {
        if (headedGrave || avoidZones == null || avoidZones.Count == 0 || path == null || path.Count < 2) return false;
        var pts = new List<(int x, int y)>(path.Count);
        for (int i = 0; i < path.Count; i++) pts.Add((path[i].x, path[i].y));
        return AIAvoidRules.CrossedZone(avoidZones, livePos.x, livePos.z, tile.x, tile.y, 0, pts) != null;
    }

    private static MoveFledRound MoveFledRoundOf(World server, Entity player, int2 tile, bool walkOnly, bool noExplosive,
        (int x, int y, int r)[] fledZones, long fledSig, Func<int2, ObjectID, bool> closeWall = null)
    {
        float now = Time.realtimeSinceStartup;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        int mapRev = AITravel.MapRev;
        string key = $"{AIAgent.Cur?.Id ?? ""}|{tile.x},{tile.y}|{(walkOnly ? 1 : 0)}|{(noExplosive ? 1 : 0)}|{(closeWall != null ? 1 : 0)}|{fledSig}";
        if (_msFledRounds.TryGetValue(key, out var rd)
            && rd.MapRev == mapRev
            && MoveStepRules.RoundKept(rd.Plan != null, now - rd.At, math.cmax(math.abs(rd.From - me)), rd.Plan != null ? rd.Plan.path.Count : 0, math.distance((float2)me, (float2)tile), true))
            return rd;
        TunnelPlan plan;
        string why;
        using (AIFrameProf.S("move.fled"))
            plan = AITunnel.Plan(server, player, tile, out why, walkOnly: walkOnly, noExplosive: noExplosive, closeWall: closeWall, extraAvoidZones: fledZones);
        rd = new MoveFledRound { At = now, From = me, MapRev = mapRev, Plan = plan, Why = why };
        _msFledRounds[key] = rd;
        if (_msFledRounds.Count > 64)
        {
            string oldest = null;
            foreach (var pair in _msFledRounds)
                if (oldest == null || pair.Value.At < _msFledRounds[oldest].At) oldest = pair.Key;
            if (oldest != null) _msFledRounds.Remove(oldest);
        }
        return rd;
    }

    // Searches detours avoiding active fled circles for destination walks, visible goal graves, and running walks before danger-row marking.
    private static void MoveDestFledDetours(World server, Entity player, MoveScriptRun run, AIObservation o,
        List<AICandidate> cands, List<MoveRow> rows, MoveRunFacts f, bool destStep, bool gateNow, float now,
        Func<int2, ObjectID, bool> placed, AISkill cur)
    {
        run.PendingContDetourSwitch = false;
        var mem = AIWayLayer.Memory.Of();
        if (mem == null || mem.FledSpots.Count == 0) return;
        TryLiveBodyPos(server, player, o, out float3 livePos);
        GoalKind moveStep = f.Step;
        bool followStep = !f.WorkApproach && moveStep == GoalKind.Follow;
        if (followStep && (!f.HostKnown || f.HostNear || f.FollowFledIgnore)) return;
        int pushSpotId = AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now);
        (int x, int y, int r)[] fledZones = null;
        long fledSig = 0;
        bool ZonesFor(int2 t)
        {
            fledZones = AIWayLayer.Memory.ActiveFledAvoidZones(MbWho, livePos.x, livePos.z, gateNow, now, true,
                followStep ? f.HostX : t.x, followStep ? f.HostY : t.y, pushSpotId, exemptNearDest: followStep);
            if (fledZones == null || fledZones.Length == 0) return false;
            fledSig = AITravelRules.AvoidZonesHash(fledZones);
            return true;
        }
        for (int i = 0; i < cands.Count && i < rows.Count; i++)
        {
            var c = cands[i];
            if (c.kind == "grave" && rows[i] is MoveRunRow gr && gr.OwnGrave && ZonesFor(c.tile))
                c.digAvoidFled = true;
        }
        if ((!destStep && !followStep) || moveStep == GoalKind.Hunt) return;
        var fp = AIPlanner.FightSpotParamsFor(MbWho);
        var avoidZones = AIPlanner.AvoidZonesNow();

        bool Crosses(int2 tile, IReadOnlyList<int2> path, out WayFail blocked)
            => mem.PeekDanger(livePos.x, livePos.z, tile.x, tile.y, gateNow, now, fp, out _, out blocked, path,
                skipSpotId: pushSpotId, hasExemptDest: followStep, exemptDestX: f.HostX, exemptDestY: f.HostY, exemptNearDest: followStep);

        bool TryFindSafeDetour(int2 tile, bool walkOnly, bool initNoExplosive, out TunnelPlan detour, out bool avoidExplosive)
        {
            detour = null;
            avoidExplosive = initNoExplosive;
            var rd = MoveFledRoundOf(server, player, tile, walkOnly, initNoExplosive, fledZones, fledSig);
            var p = rd.Plan;
            if (!CanUseDirectMovePlan(p) || p.path == null || p.path.Count < 2) return false;
            if (Crosses(tile, p.path, out _)) return false;
            if (FledDetourCrossesAvoidZone(avoidZones, livePos, tile, p.path, headedGrave: false)) return false;
            string risk = AIWallRisk.RouteText(p, q => q.RiskText(server));
            if (risk != "" && !walkOnly && !initNoExplosive)
            {
                var rdNoExp = MoveFledRoundOf(server, player, tile, false, true, fledZones, fledSig);
                var p2 = rdNoExp.Plan;
                if (CanUseDirectMovePlan(p2) && p2.path != null && p2.path.Count >= 2
                    && !Crosses(tile, p2.path, out _)
                    && !FledDetourCrossesAvoidZone(avoidZones, livePos, tile, p2.path, headedGrave: false)
                    && AIWallRisk.RouteText(p2, q => q.RiskText(server)) == ""
                    && AIDetonateRules.AvoidWayOk(p2.path.Count, p.path.Count))
                {
                    p = p2;
                    avoidExplosive = true;
                    risk = "";
                }
            }
            if (risk != "") return false;
            detour = p;
            return true;
        }

        for (int i = 0; i < cands.Count && i < rows.Count; i++)
        {
            var c = cands[i];
            var r = rows[i];
            if (r is MoveRunRow mr && mr.Dest)
            {
                if (!ZonesFor(c.tile)) continue;
                if (IsMoveFledGuardBlocked(MbWho, c.tile, fledSig, now)) continue;
                if (!Crosses(c.tile, mr.Route, out var blocked)) continue;
                run.LastFledDetourSpotId = blocked.Id;
                run.LastFledPlainSteps = mr.Route?.Count ?? mr.DestSteps;
                bool walkOnly = c.digWalkOnly || DestApproachWalkOnly;
                if (!TryFindSafeDetour(c.tile, walkOnly, c.digAvoidExplosive, out var detour, out bool avoidExplosive)) continue;

                c.digAvoidExplosive = avoidExplosive;
                c.digExplosive = false;
                mr.Explosive = false;
                if (c.digEdgeOk != null)
                    c.digEdgeOk = AIPlaceGoal.DigEdge(detour).ConvertAll(e => new int2(e.t.x, e.t.y));
                mr.Route = detour.path;
                mr.Way = AIWayLayer.Facts.FromPlan(detour, now, placed);
                mr.DestSteps = mr.Way.HasValue ? mr.Way.Value.KnownTiles : detour.path.Count;
                mr.DestWalls = mr.Way.HasValue ? mr.Way.Value.KnownWalls.Total : detour.walls.Count;
                mr.ViaDoor = MoveViaDoor(detour);
                mr.OthersWalls = 0; mr.OthersAt = ""; mr.OthersRound = false;
                MoveOthersOn(detour, mr, placed);
                if (mr.OthersWalls > 0 && placed != null)
                {
                    var rdOthers = MoveFledRoundOf(server, player, c.tile, walkOnly, avoidExplosive, fledZones, fledSig, closeWall: placed);
                    var pOthers = rdOthers.Plan;
                    if (CanUseDirectMovePlan(pOthers) && pOthers.path != null && pOthers.path.Count >= 2
                        && !Crosses(c.tile, pOthers.path, out _)
                        && !FledDetourCrossesAvoidZone(avoidZones, livePos, c.tile, pOthers.path, headedGrave: false)
                        && AIWallRisk.RouteText(pOthers, q => q.RiskText(server)) == ""
                        && !DigFillRules.KeepPlain(pOthers.TotalEst, detour.TotalEst, pOthers.partial, detour.partial))
                    {
                        detour = pOthers;
                        if (c.digEdgeOk != null)
                            c.digEdgeOk = AIPlaceGoal.DigEdge(detour).ConvertAll(e => new int2(e.t.x, e.t.y));
                        mr.OthersRound = true; mr.OthersWalls = 0; mr.OthersAt = "";
                        mr.Route = detour.path;
                        mr.Way = AIWayLayer.Facts.FromPlan(detour, now, placed);
                        mr.DestSteps = mr.Way.HasValue ? mr.Way.Value.KnownTiles : detour.path.Count;
                        mr.DestWalls = mr.Way.HasValue ? mr.Way.Value.KnownWalls.Total : detour.walls.Count;
                        mr.ViaDoor = MoveViaDoor(detour);
                    }
                }
                AIWarpRuntime.SetDirectPlan(server, player, c.tile, mr, detour);
                mr.FledDetour = true;
                run.LastFledDetourUsed = true;
                run.LastFledDetourSteps = detour.path.Count;
                run.LastFledDetourWalls = mr.DestWalls;
                c.digAvoidFled = true;
            }
            else if (moveStep == GoalKind.Grave && c.kind == "grave" && c.progress)
            {
                if (!ZonesFor(c.tile)) continue;
                if (IsMoveFledGuardBlocked(MbWho, c.tile, fledSig, now)) continue;
                int2 targetTile = c.graveHasSafeStand ? c.graveSafeStand : c.tile;
                if (mem.HasActiveDangerAt(targetTile.x, targetTile.y, gateNow, now, fp, out _, out _, pushSpotId)) continue;
                if (!Crosses(targetTile, null, out _)) continue;
                var rd = MoveFledRoundOf(server, player, targetTile, walkOnly: true, noExplosive: false, fledZones, fledSig);
                var detour = rd.Plan;
                if (CanUseDirectMovePlan(detour) && detour.path != null && detour.path.Count >= 2
                    && !Crosses(targetTile, detour.path, out _))
                {
                    r.Route = detour.path;
                    c.digAvoidFled = true;
                }
            }
            else if (c.kind == "continue" && cur != null && cur.TryFledDetourTarget(out int2 rt, out bool contWalkOnly, out bool contAvoidExplosive))
            {
                if (!ZonesFor(rt)) continue;
                if (IsMoveFledGuardBlocked(MbWho, rt, fledSig, now)) continue;
                if (!Crosses(rt, r.Route, out _)) continue;
                if (TryFindSafeDetour(rt, contWalkOnly, contAvoidExplosive, out var newRoute, out _))
                {
                    run.PendingContDetourSwitch = true;
                    if (!run.LastFledDetourUsed && r.Route != null)
                    {
                        run.LastFledDetourUsed = true;
                        run.LastFledPlainSteps = r.Route.Count;
                        run.LastFledDetourSteps = newRoute.path.Count;
                        run.LastFledDetourWalls = newRoute.walls.Count;
                    }
                }
            }
        }
    }

    // Wakes the move script immediately when a safe, non-cooling own grave comes within MoveGraveMaxDist while moving.
    private static void CheckNearbyOwnGraveWhileMoving(World server, Entity player, AIObservation o, float now)
    {
        if (!MoveScriptInCharge || Goal.kind == GoalKind.Grave) return;
        if (!DestApproachOn && Goal.kind == GoalKind.Follow) return;
        if (_inCombat || AICombatChoices.On || _needCall) return;
        if (AIBody.Current is BreakSkill curBk && curBk.IsGrave) return;
        var tracked = AIVitals.TrackedGraves();
        if (tracked == null || tracked.Count == 0) return;
        var P = MoveRunParams.For(AIAgent.Cur?.Id);
        float hpFrac = o.maxHealth > 0 ? o.health / (float)o.maxHealth : 1f;
        if (hpFrac <= P.FleeHpStart) return;
        var run = MsRun;
        if (run.St != null && run.GoalRev == AIGoals.GoalRevision && run.St.Careful) return;
        int2 meTile = AIBody.TileOf(o.pos);
        AIApproachRules.RowEnemies(true, meTile, o, P.DangerTiles, out _, out bool meOneHit);
        if (meOneHit) return;
        var lost = AIGrave.VisibleLostGraves(server, player, o.pos);
        if (lost == null || lost.Count == 0) return;
        string who = MbWho;
        AITileReader tr = null;
        HashSet<int2> blockedInView = null;
        bool dangerRead = false;
        int dHp = o.health, dMaxHp = o.maxHealth;
        float dHot = 0f;
        bool dHasFood = false;
        var avoidZones = AIPlanner.AvoidZonesNow();
        for (int i = 0; i < lost.Count; i++)
        {
            var g = lost[i];
            if (g.dist > P.MoveGraveMaxDist) continue;
            string key = "grave:" + g.e.Index;
            if (IsGraveHazardCooling(who, key, now)) continue;
            if (MoveScriptRowExcluded(key, now)) continue;
            if (run.GraveWakeAt.TryGetValue(g.e.Index, out float wokeAt) && now - wokeAt < 3f) continue;
            if (avoidZones != null && avoidZones.Count > 0 && !AIPlanner.IsMyEscortGrave(g.tile.x, g.tile.y)
                && AIAvoidRules.CrossedZone(avoidZones, o.pos.x, o.pos.z, g.tile.x, g.tile.y, AIAvoidRules.GeneralMarginTiles) != null)
                continue;
            InspectOwnGraveHazard(server, player, meTile, g.tile, ref tr, ref blockedInView,
                out bool gHaz, out bool adjHaz, out bool foundSafe, out int2 safeStand);
            bool anyHaz = gHaz || adjHaz;
            if (gHaz || (anyHaz && !foundSafe)) continue;
            AIApproachRules.RowEnemies(true, g.tile, o, P.DangerTiles, out float eDist, out bool eOneHit);
            if (eOneHit) continue;
            if (eDist >= 0f && eDist <= P.DangerTiles && !AIWayLayer.Memory.Home(g.tile.x, g.tile.y)) continue;
            if (AIWayLayer.Memory.HasFledSpots)
            {
                if (!dangerRead)
                {
                    ReadLiveDangerInput(server, player, out dHp, out dMaxHp, out dHot, out dHasFood);
                    dangerRead = true;
                }
                if (AIWayLayer.Memory.HasActiveDangerForPoint(who, o.pos.x, o.pos.z, g.tile.x, g.tile.y, now, dHp, dMaxHp, dHot, dHasFood))
                    continue;
                if (anyHaz && foundSafe && AIWayLayer.Memory.HasActiveDangerForPoint(who, o.pos.x, o.pos.z, safeStand.x, safeStand.y, now, dHp, dMaxHp, dHot, dHasFood))
                    continue;
            }
            run.GraveWakeAt[g.e.Index] = now;
            MoveScriptWake("이동 중 8칸 안 내 무덤 발견");
            return;
        }
    }
    // Registers host door callbacks on AIEdge at static initialization.
    private static void CheckNearbyLockedWarpWhileMoving(World server, Entity player, AIObservation o, float now)
    {
        if (_needCall || !MoveScriptInCharge && !GatherScriptInCharge) return;
        MoveScriptState st = MoveScriptInCharge ? (MoveScriptState)MsRun.St : GsRun.St;
        if (st == null || !AIWarpRuntime.TryUnlockRow(server, player, o, st, now, new MoveRow(), wakeOnly: true)) return;
        if (MoveScriptInCharge) MoveScriptWake("미해금 워프 지점 발견");
        else GatherScriptWake("미해금 워프 지점 발견");
    }

    private static readonly bool _msCloseHook = MoveCloseHook();
    private static bool MoveCloseHook() { AIEdge.ExtraWalkDoor = MoveScriptHostDoor; AIEdge.ExtraWalkDoorTiles = MoveScriptHostDoorTiles; return true; }
    // 이동탐험 커밋 5 호스트 문 (사용자 결정 2026-11-15): a door someone else placed is a door the walk opens, passes and closes.
    // 호스트 문 모든 걸음 (사용자 결정 2026-11-16 "B로. 있는 문을 못 지나가는게 말이 안 돼. 언제든 상호작용 가능하도록"): in every
    // walk — follow, farm, craft, place, store, no goal, a fight — as the move / gather walks before (the gate 'the move or the
    // gather rules in charge', HostDoorRulesInCharge, is gone). Kept: only a door this character saw (HostDoorBook) — the
    // planners plan on what the character observed (the travel map, AIVision); a door never seen would be a fact about ground
    // it has no look at (AITunnel reads an unseen tile as a door when PassDoorTile says so). The look runs in every body frame
    // (HostDoorFrame from AIBody.Tick, any skill, any goal) and once more when a walk takes the doors near (HostDoorLookNow from
    // AIWalkStep.TakeDoorsNow), so a door is known as soon as it is in view in any walk. Not read by the enemy reach
    // (AIEdge.Reach reads IsWalkDoorTile: a host door still stops enemies) nor by the own-door close (AIEdge.TrackDoor:
    // IsWalkDoorTile); a host door a walk opened is owed a close by the walk's door step itself (AIWalkStep.RunDoorStep →
    // AIEdge.OweHostDoor), whatever walk it is. The doors seen are kept per character (Core/AIHostDoors.cs HostDoorBook, by
    // member id and world — 호스트문채집 검수 1 M1). Team doors (AIEdge.TeamDoorTile) are every walk's and are not this
    private static readonly HostDoorBook _hostDoors = new HostDoorBook();
    private static bool MoveScriptHostDoor(int2 t) => _hostDoors.Pass(AIAgent.Cur?.Id, AIPlayerSpikeMod.WorldId, true, t);   // 호스트문채집 검수 1 M1: this world's only
    private static IEnumerable<int2> MoveScriptHostDoorTiles() => _hostDoors.Tiles(AIAgent.Cur?.Id, AIPlayerSpikeMod.WorldId, true);
    // Every body frame (AIBody.Tick, beside AIEdge.TrackDoor — any skill, any goal, a fight too): the walk's hook is kept on and the
    // doors in view are looked at every HostDoorBook.LookSeconds (the clock is the character's, so a second caller would not look twice)
    internal static void HostDoorFrame(World server, Entity player, float now)
    {
        if (AIAgent.Cur == null) return;
        // 재검수 3 고치면 좋음: the walk's hook is put on here too (the static init puts it on first; this keeps it on)
        if (AIEdge.ExtraWalkDoor == null) { AIEdge.ExtraWalkDoor = MoveScriptHostDoor; AIEdge.ExtraWalkDoorTiles = MoveScriptHostDoorTiles; }
        if (!_hostDoors.LookDue(AIAgent.Cur.Id, now)) return;
        try { MoveLookHostDoors(server, player, HostDoorArea()); } catch (Exception e) { AIPlayerSpikeMod.LogError("host door look failed", e); }
    }
    // 호스트 문 모든 걸음: a walk that takes the doors near now (AIWalkStep.TakeDoorsNow) looks first, with no clock — a door that just
    // came into view is passable in this very search
    internal static void HostDoorLookNow(World server, Entity player)
    {
        if (AIAgent.Cur == null) return;
        try { MoveLookHostDoors(server, player, HostDoorArea()); } catch (Exception e) { AIPlayerSpikeMod.LogError("host door look failed", e); }
    }
    // for the seen line: the goal and the skill the look happened in
    private static string HostDoorArea() => $"{Goal.kind}/{AIBody.Current?.Name ?? "none"}";
    // seen in view: a door that is not this character's own (AIEdge.IsWalkDoorTile) is remembered; a remembered tile seen with no door is forgotten
    // (area: the goal / skill of the look, for the line). 호스트문채집 검수 1 M1: in this world's book. L1: a team door
    // (AIEdge.TeamDoorTile: every walk passes it anyway) is not a host door — not noted, and forgotten if it was
    private static void MoveLookHostDoors(World server, Entity player, string area)
    {
        var pos = AIBody.Pos(server, player); var me = AIBody.TileOf(pos); string id = AIAgent.Cur.Id, world = AIPlayerSpikeMod.WorldId;
        var doors = AIDoorFacts.InWindowFactsLastByTile(server, me, 24, pos);
        var passable = new HashSet<int2>();
        foreach (var kv in doors)
        {
            var df = kv.Value;
            if (df.Kind == DoorKind.Auto && !df.IsOpen && !df.IsActivating && !df.IsPowered && AIVision.CanSee(pos, (float2)kv.Key))
                AIDoorFacts.InspectCircuit(server, ref df, me, pos, player);
            if (!AIDoorFacts.IsPassableDoor(in df)) continue;
            passable.Add(kv.Key);
            if (!AIEdge.IsWalkDoorTile(kv.Key) && !AIEdge.TeamDoorTile(kv.Key) && AIVision.CanSee(pos, (float2)kv.Key) && _hostDoors.Note(id, world, kv.Key))
                AIPlayerSpikeMod.Log($"EDGE host door: someone else's door {df.Id} ({df.Kind}) at ({kv.Key.x},{kv.Key.y}) seen — every walk may open, pass and close it area={area}");
        }
        _hostDoors.Forget(id, world, t => !passable.Contains(t) && AIVision.CanSee(pos, (float2)t) || AIEdge.IsWalkDoorTile(t) || AIEdge.TeamDoorTile(t));
    }
    // the first host door a planned way goes through ("" none; 호스트문채집 검수 1 L1: a team door is not one — no host door words for it)
    private static string MoveViaDoor(TunnelPlan way)
    {
        if (way == null) return "";
        foreach (var p in way.path) if (!AIEdge.IsWalkDoorTile(p) && !AIEdge.TeamDoorTile(p) && AIEdge.PassDoorTile(p)) return $"({p.x},{p.y})";
        return "";
    }
    // Records whether this build's exploration verdict found no way out on foot.
    // no way out on foot (AIBrain.Candidates.Explore.cs JudgeDigs, MoveStepRules.JudgeOthersNoWay) — its digs past the base perimeter are
    // offered there. Set by
    // every JudgeDigs that judges (false when not trapped); a build without one keeps false (BuildContext.Trapped's default)
    // 이동 갇힘 파나감 2: judged (JudgeDigs past its early returns): the character's trapped dig keys start afresh
    internal static void MoveCommonJudgeTrapped(bool trapped, bool judged = false) { if (_building != null) _building.Trapped = trapped; if (judged) _mcTrapped.Judged(AIAgent.Cur?.Id, Time.realtimeSinceStartup); }
    // Tracks dig keys offered during a trapped exploration verdict so WalkPolicy can open them.
    private static readonly TrappedDigs _mcTrapped = new TrappedDigs();
    internal static void MoveCommonTrappedMark(AICandidate c) { if (c != null && _building != null && _building.Trapped) _mcTrapped.Mark(AIAgent.Cur?.Id, c.key, Time.realtimeSinceStartup); }
    private static MoveRunState MsState(MoveScriptRun run, float now)
    {
        int rev = AIGoals.GoalRevision;
        if (run.St != null && run.GoalRev == rev) return run.St;
        if (run.St != null) MoveScriptStats(run, now, "goal changed");
        uint seed = run.St != null ? run.St.Seed * 1664525u + 1013904223u : (uint)Environment.TickCount ^ (uint)(AIAgent.Cur.Id ?? "").GetHashCode() ^ 0x9E3779B9u;
        // the SideNone of the run that stands halted now — the old state's latest or the member's hand-over (MoveRunState.HandoverPick:
        // the same run, not old) — taken over as another's halt
        var ts = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current as TravelSkill : null;
        var hand = MoveRunState.HandoverPick(run.St?.LastSideNone(), run.Handover, ts?.Key, ts?.Run ?? -1, ts != null && ts.HaltWhy == MoveHalt.SideNone, now, MoveRunParams.For(AIAgent.Cur.Id));
        run.Handover = null;
        run.St = new MoveRunState(seed); run.GoalRev = rev; run.SuppressAfterBuildRev = -1; run.Standing = 0f; run.UpperCalls = 0; run.LastStats = now; run.Pending = false; run.Pick = null; run.IdleSince = -1f;
        run.DigTrackInit = false; run.DigStartTile = default; run.DigWallsMined = 0;
        run.ConsecutiveErrors = 0; run.ErrorReported = false;
        run.St.Way = AIWayLayer.Memory.Of();   // the member's failure memory: the same whatever the goal
        run.St.GraveHazardCooldowns = GraveHazardCooldownsOf(AIAgent.Cur?.Id);
        AIPlayerSpikeMod.Log($"SCRIPT move rules in charge of goal '{Goal.Text}' (rev {rev}); seed={run.St.Seed} area=move");
        if (hand != null)
        {
            run.St.Take(hand, now, MoveRunParams.For(AIAgent.Cur.Id));
            AIPlayerSpikeMod.Log($"SCRIPT move end taken over {hand.Halt} {hand.HaltId} (run {hand.RunKey} still stands) area=move");
        }
        return run.St;
    }
    private static void MoveScriptStats(MoveScriptRun run, float now, string why)
    {
        if (run.St == null || run.St.Decisions == 0) return;
        run.LastStats = now;
        var hs = new List<string>(); foreach (var kv in run.St.ByHalt) hs.Add(kv.Key + " " + kv.Value);
        AIPlayerSpikeMod.Log($"SCRIPT-STATS ({why}) goal rev {run.GoalRev}: {run.St.StatsText(run.Standing, run.UpperCalls)}; excluded now {run.St.ExcludedCount(now)}; halts {run.St.Halts} [{string.Join(", ", hs)}] area=move");
    }

    // Every frame of the brain tick: the seconds the body stood with nothing running while the rules were in charge; time
    // outside them (a fight, a list) is not theirs.
    private static void MoveScriptFrame(World server, Entity player, float now, bool running)
    {
        var run = MsRun;
        float dt = run.LastFrame < 0f ? 0f : math.min(0.5f, now - run.LastFrame);
        run.LastFrame = now;
        DestApproachFrame(server, player, now);
        AITeammates.SampleWorldHost(server, player, now);
        if (!MoveScriptInCharge) { run.PeerGraveWaiting = false; if (run.St != null) run.St.AwayAt(now); return; }
        if (AIMoveTacticClient.HasPendingForCurrent())
            TryPollMoveTactic(server, player, now);
        UpdateMoveTactic(server, player, now);
        if (run.NeedObserveAfterHoe)
        {
            AITravel.ObserveView(server, player, true);
            run.NeedObserveAfterHoe = false;
        }
        if (run.St == null) return;
        if (!running) run.Standing += dt;
        if (run.GoalRev == AIGoals.GoalRevision && now - run.LastStats >= 60f) MoveScriptStats(run, now, "60s");
    }

    private static bool AreAllMoveHoeTargetsCleared(World server, List<int2> targets)
    {
        if (server == null || !server.IsCreated || targets == null) return false;
        var tr = new AITileReader(server);
        if (!tr.Ok) return false;
        var map = AIHoeFloor.ReadTileMap(server);
        if (!AIHoeFloor.MapReady(map)) return false;
        foreach (var t in targets)
            if (AIHoeFloor.TryNaturalFloorAt(server, tr, map, t, out _, out _, out _, out _)) return false;
        return true;
    }

    private static void FinishMoveHoe(MoveScriptRun run, float now, bool cleared, string why)
    {
        run.NeedObserveAfterHoe = true;
        run.HoeWorld = null;
        AIDestGlobalPath.Invalidate();
        if (cleared)
        {
            run.St.ClearHazardBouncesAndDefer(AIMoveTacticClient.ActiveBouncedKeyForCurrent(now));
            AIMoveTacticClient.CancelActiveBlock("이동 바닥 괭이질 완료");
        }
        else AIMoveTacticClient.NoteBlockFailed(string.IsNullOrEmpty(why) ? "차단 자연 바닥 잔존" : why, now);
        MoveScriptWake("이동 바닥 괭이질 종료");
    }

    private static void StartMoveHoe(World server, Entity player, MoveScriptRun run, float now, int2? dest)
    {
        if (AIMoveTacticClient.ActiveBlockForCurrent(now) != MoveTacticBlock.HoeFloor) return;
        var targets = AIMoveTacticClient.ActiveHoeTargetsForCurrent();
        var tr = new AITileReader(server);
        if (targets == null || !tr.Ok) { FinishMoveHoe(run, now, false, "바닥 확인 실패"); return; }
        var map = AIHoeFloor.ReadTileMap(server);
        if (!AIHoeFloor.MapReady(map)) { FinishMoveHoe(run, now, false, "바닥 정보 확인 실패"); return; }
        var live = targets.FindAll(t => AIHoeFloor.TryNaturalFloorAt(server, tr, map, t, out _, out _, out _, out _));
        if (live.Count == 0) { FinishMoveHoe(run, now, true, ""); return; }
        if (!AIHoeFloor.HasWorkingHoe(server, player)) { FinishMoveHoe(run, now, false, "괭이 없음/파손"); return; }
        var set = new HashSet<int2>(live);
        var skill = new HoeFloorSkill(new HoeFloorRequest
        {
            Targets = live, FilterItem = ObjectID.None, InArea = set.Contains, SafeStandOnly = true,
            AvoidFledZones = () => TunnelSkill.ExtraAvoidZonesNowFor(server, player, dest),
            WaitPull = false, LiveMaxGain = null, Key = MoveRunState.MoveHoeKeyHead + live[0].x + "," + live[0].y
        });
        run.HoeWorld = server;
        run.IdleSince = -1f;
        try { AIBody.StartSkill(server, player, skill, now); }
        catch (Exception e) { FinishMoveHoe(run, now, false, e.Message); return; }
        if (AIMoveTacticClient.ActiveBlockForCurrent(now) == MoveTacticBlock.HoeFloor
            && (skill.Status == SkillStatus.Failed || AIBody.Current != skill))
            FinishMoveHoe(run, now, false, "이동 괭이질 시작 실패");
    }

    private static void MoveScriptEnded(AISkill s, float now)
    {
        try { AIFarExplore.WalkEnded(s, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("far exploration: walk end failed", e); }
        try { AIDestGlobalPath.WalkEnded(s, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("dest global path: walk end failed", e); }
        if (!MoveScriptGoal || string.IsNullOrEmpty(s.Key)) return;
        if (!_msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null || run.GoalRev != AIGoals.GoalRevision) return;
        if (!_applying) run.IdleSince = now;
        bool isTunnel = false;
        if (s is TunnelSkill dug)
        {
            isTunnel = true;
            if (IsDigExploreMode) run.DigWallsMined += dug.WallsMined;
        }
        // 커밋 5 바꿈 2: the bag sort after the grave ended (done or failed): the step may end now (a cut one stays owed until the hold's limit)
        if (s.Key.StartsWith(MoveRunState.TidyKeyHead, StringComparison.Ordinal) && s.Status != SkillStatus.Cancelled)
        {
            run.TidyDoneRev = AIGoals.GoalRevision; AIGoals.CheckSoon();
            AIPlayerSpikeMod.Log($"SCRIPT move grave tidy: {s.Status} — {Trim(s.Reason, 200)} area=move");
        }
        if (s is EatSkill mvEs)
        {
            if (!mvEs.Consumed) run.St.RollbackUnappliedEat(s.Key);
            else run.St.ClearEatCommit();
            if (mvEs.FailedByCooldown) { run.St.ClearCommit(); return; }
        }
        int endStatus = s.Status == SkillStatus.Done ? 0 : s.Status == SkillStatus.Failed ? 1 : 2;
        if (AIDetonateRules.HeldByBlast(endStatus, s.Key, AIDetonate.BlastBlockAt, now)) endStatus = 2;   // a failure the blast move filter just held is no failure of the rules (as the gather script's)
        bool isGraveHaz = endStatus == 2 && s is BreakSkill grBk && grBk.IsGrave && HazardStepSkill.IsHazardCancelReason(s.Reason);
        bool isTravelHaz = endStatus == 2 && s is TravelSkill && HazardStepSkill.IsHazardCancelReason(s.Reason);
        bool isTunnelHaz = endStatus == 2 && isTunnel && HazardStepSkill.IsHazardCancelReason(s.Reason);
        bool hazardCancelled = isGraveHaz || isTravelHaz || isTunnelHaz;
        bool externalCancelled = endStatus == 2 && (IsExternalMoveCancelActive || s.ExternalMoveCancel);
        var walkEnd = AIWayLayer.EndOf(s, now);
        string travelExitKey = isTravelHaz ? (!string.IsNullOrEmpty(walkEnd?.ChoiceKey) ? walkEnd.ChoiceKey : MoveRunState.RunExitKey(s.Key)) : null;
        WayPlace travelExitPlace = !string.IsNullOrEmpty(travelExitKey) ? WayNotes.PlaceOfKey(travelExitKey) : default;
        bool inBase = false;
        if (travelExitPlace.Some)
        {
            inBase = AIWayLayer.Memory.Home(travelExitPlace.X, travelExitPlace.Y);
        }
        else if (walkEnd != null)
        {
            int bx = walkEnd.Place.Kind != WalkPlaceKind.None ? walkEnd.Place.X : walkEnd.At.x;
            int by = walkEnd.Place.Kind != WalkPlaceKind.None ? walkEnd.Place.Y : walkEnd.At.y;
            inBase = AIWayLayer.Memory.Home(bx, by);
        }
        try
        {
            run.St.NoteEnd(walkEnd, endStatus, now, MoveRunParams.For(AIAgent.Cur.Id), hazardCancelled,
                isTravel: isTravelHaz, isTunnel: isTunnelHaz, inBase: inBase, externalCancelled: externalCancelled);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: end note failed", e); }
        var activeBlk = AIMoveTacticClient.ActiveBlockForCurrent(now);
        if (activeBlk == MoveTacticBlock.HoeFloor)
        {
            if (!IsMoveHoe(s) || (endStatus == 2 && !HazardStepSkill.IsHazardCancelReason(s.Reason))) return;
            bool cleared = AreAllMoveHoeTargetsCleared(run.HoeWorld, AIMoveTacticClient.ActiveHoeTargetsForCurrent());
            FinishMoveHoe(run, now, cleared, s.Reason);
            return;
        }
        if (activeBlk != MoveTacticBlock.None && activeBlk != MoveTacticBlock.ReplanUpper)
        {
            if (endStatus == 1 || hazardCancelled)
            {
                AIMoveTacticClient.NoteBlockFailed(string.IsNullOrEmpty(s.Reason) ? s.Status.ToString() : Trim(s.Reason, 60), now);
            }
            else if (activeBlk == MoveTacticBlock.DetourDry && MoveRunState.IsDestFarKey(s.Key) && AIMoveTacticClient.IsDetourDryDirectWalkActiveForCurrent())
            {
                if (endStatus == 0)
                    AIMoveTacticClient.CancelActiveBlock("전역 마른 직통 도착 완료");
                else if (!_applying || !MoveRunState.IsDestFarKey(AIMoveTacticClient.ApplyingSkillKeyForCurrent()))
                    AIMoveTacticClient.CancelActiveBlock("전역 마른 직통 취소");
            }
        }
    }

    // an exit's mouth cells and way out from the build's x · y · dir threes (null: not known)
    private static (int x, int y, int dir)[] MoveMouth(int[] m)
    {
        if (m == null || m.Length < 3) return null;
        var a = new (int x, int y, int dir)[m.Length / 3];
        for (int i = 0; i < a.Length; i++) a[i] = (m[i * 3], m[i * 3 + 1], m[i * 3 + 2]);
        return a;
    }
    // The move build adds the travel observation's entrance, the map's dead-end corridor, visits, rooms and the exit's mouth to the shared exit row.
    private static void MoveScriptExitRow(MoveRow r, AICandidate c, AIObservation o, MoveScriptState st, ref AIExploreJudge.Look look, ref AITravelRules.Cell at, ref AIAreaRules.Map areas, ref int headWalk)
    {
        if (look == null) { at = AITravel.Cell(AIBody.TileOf(o.pos)); look = AITravel.Judge(at); }
        var judge = look; var gate = AITravel.Cell(c.tile); var here = at;
        AIAreaRules.Area space = null;
        if (c.exploreArea != 0) { if (areas == null) areas = AITravel.Areas(at); space = AITravel.AreaById(areas, c.exploreArea); }
        var v = space != null ? judge.Exit(gate, cell => space.Contains(cell), space.Index + 1) : judge.Exit(gate, cell => cell.Equals(here));
        r.ReadExit(judge, v, gate, here, space, st, ref headWalk);
        r.Entrance = c.exploreEntrance; r.DeadEnd = c.exploreDeadEndShape; r.Visits = c.exploreVisits; r.ToRooms = c.exploreTo; r.Mouth = MoveMouth(c.exploreMouth);
    }

    // Restore the running action's commit before retrying a failed pick.
    private static bool MoveScriptPickSafe(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = MsRun;
        string liveRunKey = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current.Key : "";
        bool hadSnap = run.St != null && run.GoalRev == AIGoals.GoalRevision
            && !string.IsNullOrEmpty(liveRunKey) && run.St.CommitRunKey == liveRunKey;
        MoveRunState.CommitSnapshot snap = hadSnap ? run.St.SaveCommit() : default;
        try
        {
            MoveScriptPick(server, player, now, prepared, o, cands);
            run.ConsecutiveErrors = 0;
            run.ErrorReported = false;
            return true;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("SCRIPT move pick failed", e);
            run.Pending = false;
            run.Pick = null;
            run.Row = null;
            run.Decision = null;
            if (hadSnap && run.St != null && run.GoalRev == AIGoals.GoalRevision)
            {
                run.St.RollbackUnappliedExitPick();
                run.St.RestoreCommit(in snap);
                run.St.CancelPendingReplan();
            }
            else if (run.St != null)
            {
                run.St.RollbackUnappliedExitPick();
                run.St.ClearCommit();
                run.St.CancelPendingReplan();
            }
            run.ConsecutiveErrors++;
            if (run.ConsecutiveErrors <= 2)
            {
                _retryAt = now + Math.Max(0.5f, Settings().waitSeconds);
                _needCall = true;
                _needReason = "이동탐험 스크립트 예외 뒤 재시도";
            }
            else
            {
                if (!run.ErrorReported && !AIPlanner.ReplanPending)
                {
                    var ev = EventRecord.ReplanMoveScriptStall(
                        $"{MoveRunState.StepWord(Goal.kind)}: 스크립트 내부 예외 {run.ConsecutiveErrors}회 반복 — {e.Message}",
                        AIStallText.SplitTargets(_blockNote));
                    try
                    {
                        AIPlanner.RequestReplan(server, player, ev);
                        run.ErrorReported = true;
                    }
                    catch (Exception re) { AIPlayerSpikeMod.LogError("move rules: exception replan request failed", re); }
                }
                _retryAt = now + 5f;
                _needCall = false;
            }
            return true;
        }
    }
    // Read-only cumulative walls mined and distance from start during dig-explore mode.
    internal static DigExploreFact DigExploreSummary(World server, Entity player)
    {
        FarWalkFact farWalk = null; FarFacts far = null;
        try { farWalk = AIFarExplore.WalkFact(); far = AIFarExplore.Told; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("far exploration: report facts failed", e); }
        if (!IsDigExploreMode) return farWalk == null && far == null ? DigExploreFact.Inactive : new DigExploreFact(false, 0, 0, farWalk, far);
        int finishedWalls = 0;
        bool trackInit = false;
        int2 startTile = default;
        if (_msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.GoalRev == AIGoals.GoalRevision)
        {
            finishedWalls = run.DigWallsMined;
            trackInit = run.DigTrackInit;
            startTile = run.DigStartTile;
        }
        var cts = AIBody.Current as TunnelSkill;
        bool curSameGoal = cts != null && cts.Status == SkillStatus.Running && cts.ObservationGoalRevision == AIGoals.GoalRevision;
        int walls = MoveBlindRules.DigExploreTotalWalls(finishedWalls, curSameGoal ? cts.WallsMined : 0, curSameGoal);
        int dist = trackInit && server != null && server.IsCreated && server.EntityManager.Exists(player)
            ? (int)math.round(math.distance((float2)startTile, AIBody.Pos(server, player).xz))
            : 0;
        return new DigExploreFact(true, walls, dist, farWalk, far);
    }

    private static bool IsAgentOpeningOwnGrave(AIAgent agent)
    {
        if (agent == null || !AIPlayerSpikeMod.IsJoined(agent)) return false;
        using (AIAgent.Enter(agent))
        {
            var cur = AIBody.Current;
            if (cur is BreakSkill bk && bk.Status == SkillStatus.Running && bk.IsGrave) return true;
            if (_msRuns.TryGetValue(agent.Id ?? "", out var r) && r.St != null
                && r.GoalRev == AIGoals.GoalRevision
                && r.St.CommitCat == MoveRunState.CatFollowGrave)
                return true;
        }
        return false;
    }

    private static bool TryFindNearbyEscortPeerOpeningGrave(World server, float3 myPos, float maxDist, out string label)
    {
        label = "";
        var me = AIAgent.Cur;
        if (me == null || server == null || !server.IsCreated) return false;
        float bestDist = float.MaxValue;
        foreach (var peer in AIAgent.All)
        {
            if (peer == null || ReferenceEquals(peer, me) || !AIPlayerSpikeMod.IsJoined(peer)) continue;
            var pe = AIPlayerSpikeMod.ServerPlayerOf(peer);
            if (pe == Entity.Null || !server.EntityManager.Exists(pe)) continue;
            if (!AITeammates.IsTargetAlive(server, pe)) continue;
            float3 ppos = AIBody.Pos(server, pe);
            float dist = math.distance(myPos.xz, ppos.xz);
            if (float.IsNaN(dist) || dist > maxDist || dist >= bestDist) continue;
            if (!AIVision.CanSee(myPos, ppos.xz)) continue;
            bool followsMe = false;
            using (AIAgent.Enter(peer))
            {
                var pg = AIGoals.Goal;
                if (pg != null && pg.IsReal && pg.kind == GoalKind.Follow && !string.IsNullOrEmpty(pg.where))
                {
                    var target = AIAgent.Find(pg.where);
                    followsMe = target != null && string.Equals(target.Id, me.Id, StringComparison.Ordinal);
                }
            }
            if (!followsMe && !AIPlanner.SharesActiveEscortWith(me.Id, peer.Id)) continue;
            if (!IsAgentOpeningOwnGrave(peer)) continue;
            bestDist = dist;
            label = peer.Name ?? peer.Id;
        }
        return !string.IsNullOrEmpty(label);
    }

    internal static void WakeEscortLeadersForGraveOpen(AIAgent opener)
    {
        if (opener == null || !AIPlayerSpikeMod.IsJoined(opener)) return;
        string followTargetId = null;
        using (AIAgent.Enter(opener))
        {
            var g = AIGoals.Goal;
            if (g != null && g.IsReal && g.kind == GoalKind.Follow && !string.IsNullOrEmpty(g.where))
                followTargetId = AIAgent.Find(g.where)?.Id;
        }
        foreach (var other in AIAgent.All)
        {
            if (other == null || ReferenceEquals(other, opener) || !AIPlayerSpikeMod.IsJoined(other)) continue;
            bool related = (!string.IsNullOrEmpty(followTargetId) && string.Equals(other.Id, followTargetId, StringComparison.Ordinal))
                || AIPlanner.SharesActiveEscortWith(other.Id, opener.Id);
            if (!related) continue;
            using (AIAgent.Enter(other))
            {
                if (!MoveScriptInCharge || Goal.kind == GoalKind.Follow) continue;
                _needCall = true;
                _needReason = "동행 동료 무덤 열기 대기 확인";
                _retryAt = 0f;
                _lastCallStart = -999f;
            }
        }
    }

    private static void MoveScriptPick(World server, Entity player, float now, Preparation prepared, AIObservation o, List<AICandidate> cands)
    {
        var run = MsRun; var st = MsState(run, now); var P = MoveRunParams.For(AIAgent.Cur.Id);
        if (IsDigExploreMode && !run.DigTrackInit)
        {
            run.DigStartTile = AIBody.TileOf(o.pos);
            run.DigTrackInit = true;
        }
        if (run.CombatN != AICombatChoices.N) { if (run.CombatN >= 0) st.AwayAt(now); run.CombatN = AICombatChoices.N; }   // a combat mode since the last pick: the rules were away (the frame hook may not run in a fight)
        bool checkGotoTarget = !DestApproachOn && Goal.kind == GoalKind.Goto;
        GoalTargetVerdict gotoVerdict = checkGotoTarget ? AIPlaceGoal.EvaluateGotoTarget(server, player) : GoalTargetVerdict.Valid();
        if (checkGotoTarget && gotoVerdict.Status != GoalTargetStatus.Valid)
        {
            run.Pending = false; run.Pick = null; run.Row = null; run.Decision = null;
            run.LastBlindWaiting = false;
            S._msProgressing = false;
            S._msProgressingGoalRev = AIGoals.GoalRevision;
            run.SuppressAfterBuildRev = Revision;
            st.ClearCommit();
            AIGoals.CheckSoon();
            float prepMsEarly = RecordScriptDecision(now, prepared, o, cands);
            AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule=M-목적지종료대기 pick=[none] why='goto 대상 상태 확정({gotoVerdict.Status}) — 다음 틱 목표 정산 대기' prep={prepMsEarly:F1}ms area=move");
            return;
        }
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        run.PendingContDetourSwitch = false;
        run.LastFledDetourSpotId = -1;
        run.LastFledDetourUsed = false;
        run.LastFledPlainSteps = run.LastFledDetourSteps = run.LastFledDetourWalls = 0;
        int2 meTile = AIBody.TileOf(o.pos);
        AITileReader graveTr = null;
        HashSet<int2> graveBlocked = null;
        var rows = new List<MoveRow>(cands.Count);
        AIExploreJudge.Look look = null; AITravelRules.Cell at = AITravel.Cell(AIBody.TileOf(o.pos)); AIAreaRules.Map areas = null; int headWalk = -2;
        GoalKind moveStep = DestApproachOn ? GoalKind.Goto : Goal.kind;
        bool destStep = MoveRunState.IsDest(moveStep);
        bool followStep = moveStep == GoalKind.Follow;
        FollowHostState host = followStep && prepared != null ? prepared.FollowHost : default;
        int2 approachDest = default;
        bool hasApproachDest = DestApproachOn && DestApproachDest(out approachDest, out _);
        Func<int2, ObjectID, bool> placed = null;
        try { placed = AIWayLayer.PlacedWallCloser(server, player); } catch { }
        foreach (var c in cands)
        {
            var r = new MoveRunRow
            {
                Kind = c.kind ?? "", Key = c.key ?? "", Progress = c.progress, DigOut = c.digOut, DigMark = c.exploreDig, ExitMark = c.exploreExit,
                Heal = c.kind == "eat" && (c.combatHeal || c.healOverTime),
                Dist = math.distance(o.pos.xz, (float2)c.tile),
                ExKey = MoveRunState.ExKeyOf(c.kind ?? "", c.key ?? "", c.tile.x, c.tile.y),
            };
            if (followStep)
            {
                r.FollowHost = c.kind == "follow" && c.progress;
                r.WayLost = c.kind == "follow" && AIWayLayer.Choices.WayLost(c.key);
                r.PathBlocker = c.pathBlocker;
                r.HostWatchWait = c.kind == "wait" && c.entity != Entity.Null;
                r.BossStand = c.bossStand;
            }
            if (c.kind == "explore" || c.kind == "travel_turn")
            {
                try { MoveScriptExitRow(r, c, o, st, ref look, ref at, ref areas, ref headWalk); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: exit verdict failed", e); r.ExitMark = AIExploreJudge.ExitKnown; }
            }
            // A non-map-verdict dig whose planned way breaks an explosive wall with no avoid route offered is marked from candidate build facts.
            if (c.kind == "dig" && c.exploreDig == 0 && c.digExplosive) r.Explosive = true;
            // A dig offered by the watch uses the unified in-base placed-wall rule.
            // 헤맴 상한 (DriftTiles) · 못 본 곳 파기: a dig's place (the target tile) — the fence reads it (MoveRunState.DriftAway); the
            // build's dig into ground not seen yet is marked (its way was checked for walls someone else made when it was offered)
            if (c.kind == "grave") { r.X = c.tile.x; r.Y = c.tile.y; }
            if (c.kind == "grave")
            {
                bool isGround = c.key != null && c.key.StartsWith(AIGrave.GroundKeyHead, StringComparison.Ordinal);
                r.OwnGrave = !isGround;
                if (r.OwnGrave)
                {
                    bool isGoalGrave = moveStep == GoalKind.Grave && c.progress;
                    InspectOwnGraveHazard(server, player, meTile, c.tile, ref graveTr, ref graveBlocked,
                        out bool gHaz, out bool adjHaz, out bool foundSafe, out int2 safeStand);
                    bool anyHaz = gHaz || adjHaz;
                    c.graveHasSafeStand = anyHaz && foundSafe;
                    c.graveSafeStand = c.graveHasSafeStand ? safeStand : default;
                    r.GraveHazard = isGoalGrave ? (anyHaz && !foundSafe) : (gHaz || (anyHaz && !foundSafe));
                }
            }
            if (c.kind == "dig")
            {
                r.X = c.tile.x; r.Y = c.tile.y; r.Blind = c.digBlind; r.DigWall = c.digWall; r.EstSeconds = c.exploreEstSeconds; r.HasFill = c.exploreHasFill; r.WalkOnly = c.digWalkOnly;
                if (prepared != null && prepared.Context != null && prepared.Context.Plans != null)
                {
                    if (c.digBlind)
                    {
                        if (TryBlindCachedPlan(prepared.Context.Plans, c.tile, prepared.Context.Trapped, out var blindPlan, c.digMaxFills)) r.Route = blindPlan.path;
                    }
                    else
                    {
                        long key = ((long)c.tile.x << 32) ^ (uint)c.tile.y;
                        if (c.digWalkOnly && prepared.Context.Plans.TryGetValue(WalkOnlyKey(key), out var walkPlanned) && walkPlanned.plan != null) r.Route = walkPlanned.plan.path;
                        else if (c.digAvoidExplosive && prepared.Context.Plans.TryGetValue(NoExplosiveKey(key), out var round) && round.plan != null) r.Route = round.plan.path;
                        else if (prepared.Context.Plans.TryGetValue(key, out var planned) && planned.plan != null) r.Route = planned.plan.path;
                    }
                }
            }
            if (c.kind == "farwalk") { r.X = c.tile.x; r.Y = c.tile.y; r.Route = c.farRoute; }
            if (c.kind == "continue")
            {
                r.WalkOnly = cur != null && cur.IsWalkOnly;
                r.Route = RunningPlannedRoute(server, player, o, cur);
                if (cur is BreakSkill curGrave && curGrave.IsGrave)
                {
                    var gt = EntityTile(server, curGrave.Target);
                    if (gt.HasValue)
                    {
                        r.X = gt.Value.x;
                        r.Y = gt.Value.y;
                        bool isGoalGrave = moveStep == GoalKind.Grave && c.progress;
                        InspectOwnGraveHazard(server, player, meTile, gt.Value, ref graveTr, ref graveBlocked,
                            out bool gHaz, out bool adjHaz, out bool foundSafe, out _);
                        bool anyHaz = gHaz || adjHaz;
                        bool standHaz = curGrave.SafeStand.HasValue
                            && AIContinuousHazard.IsTileHazardous(server, graveTr ?? (graveTr = new AITileReader(server)), curGrave.SafeStand.Value.x, curGrave.SafeStand.Value.y);
                        r.GraveHazard = standHaz || (isGoalGrave ? (anyHaz && !foundSafe) : (gHaz || (anyHaz && !foundSafe)));
                    }
                }
            }
            // 커밋 5: a goto / home / grave step's destination walks (a goal dig: progress, not the map verdict's, not a way out),
            // the base keeping's repair rows and the wall blocks lying about (바꿈 1)
            if (destStep || followStep)
            {
                try
                {
                    if (c.kind == "dig" && c.progress && c.exploreDig == 0 && !c.digOut && !c.bossStand && MoveRunState.DestWalkKey(c.key) && (!hasApproachDest || math.cmax(math.abs(c.tile - approachDest)) <= 1)) MoveDestRow(server, player, r, c, placed);
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: destination row failed", e); }
            }
            // how near the choice's place is to an enemy in view (the danger state leaves such places out)
            if (c.kind != "eat" && c.kind != "continue" && c.kind != "wait" && c.kind != "retreat" && c.kind != "away" && c.kind != "stop_action")
                AIApproachRules.RowEnemies(c.hasTile, c.tile, o, P.DangerTiles, out r.EnemyDist, out r.OneHitEnemy);
            if (r.EnemyDist >= 0f) r.InBase = AIWayLayer.Memory.Home(c.tile.x, c.tile.y);
            if (moveStep == GoalKind.Hunt && r.Dest) { r.EnemyDist = -1f; r.OneHitEnemy = false; }
            rows.Add(r);
        }
        bool hasGlobalDest = false;
        int2 globalDestTile = default;
        string globalDestLabel = "";
        if (destStep)
        {
            if (checkGotoTarget && gotoVerdict.HasCenter)
            {
                hasGlobalDest = true;
                globalDestTile = new int2(gotoVerdict.CenterX, gotoVerdict.CenterY);
                globalDestLabel = gotoVerdict.Label ?? "";
            }
            else if (MoveDest(server, player, out int2 dt0, out string dl0))
            {
                hasGlobalDest = true;
                globalDestTile = dt0;
                globalDestLabel = dl0 ?? "";
            }
        }
        else if (followStep && host.Known && !host.Near
            && (!host.Visible || st.FollowVisibleNeedsDest(rows, host.Visible, host.Key ?? "", cur?.Key ?? "", DestApproachWalkOnly, now, P)))
        {
            hasGlobalDest = true;
            globalDestTile = new int2((int)math.round(host.X), (int)math.round(host.Y));
            globalDestLabel = host.Label ?? "";
        }
        if (hasGlobalDest && moveStep == GoalKind.Grave && !DestApproachOn
            && rows.Exists(x => (x.Kind == "grave" || x.Kind == "continue") && x.Progress && x.GraveHazard))
        {
            hasGlobalDest = false;
            AIDestGlobalPath.Invalidate();
        }
        var f = new MoveRunFacts { Step = moveStep, Now = now, X = o.pos.x, Y = o.pos.z, Hp = o.health, MaxHp = o.maxHealth, Hunger = o.hunger, ReplanPending = AIPlanner.ReplanPending, HeadWalk = Math.Max(-1, headWalk), DigMode = IsDigExploreMode, RunningKey = cur?.Key ?? "", GoalRev = AIGoals.GoalRevision, FightSpotParams = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id) };
        if (hasGlobalDest) { f.HasDest = true; f.DestX = globalDestTile.x; f.DestY = globalDestTile.y; }
        f.WorkApproach = DestApproachOn;
        f.DestWalkOnly = DestApproachWalkOnly;
        if (followStep)
        {
            f.HostKnown = host.Known;
            f.HostVisible = host.Visible;
            f.HostAlive = host.Alive;
            f.BoatTransitionActive = AIGoals.BoatTransitionActive?.Invoke() == true;
            f.NeedsBoatDisembark = host.NeedsBoatDisembark || f.BoatTransitionActive;
            f.HostNear = host.Near && !f.NeedsBoatDisembark;
            f.HostIsAi = host.IsAi;
            f.HostKey = host.Key ?? "";
            f.HostLabel = host.Label ?? "";
            f.HostX = host.X;
            f.HostY = host.Y;
            if (host.Known && !host.Near)
            {
                f.HasDest = true;
                f.DestX = host.X;
                f.DestY = host.Y;
                f.DestLabel = host.Label ?? "";
                if (!rows.Exists(x => x is MoveRunRow d && d.Dest))
                    f.DestWhy = host.DestWhy ?? "";
            }
            var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, moveStep, f.WorkApproach,
                f.HostKnown, f.HostKey, f.HostX, f.HostY);
            f.FollowFledIgnore = policy.followCloseIgnore;
            var bodyPos = AIBody.Pos(server, player);
            f.X = bodyPos.x; f.Y = bodyPos.z;
        }
        StepFoodFill(server, player, o, cands, rows, f,
            beforeDangerMark: gateNow => MoveDestFledDetours(server, player, run, o, cands, rows, f, destStep, gateNow, now, placed, cur));   // 체력 먹기 · 배고픔 먹기 순서: R3's heal numbers, R4's order facts
        DestGlobalFacts destFarFacts = null;
        if (hasGlobalDest)
        {
            bool hasFullInWindow = rows.Exists(x => x is MoveRunRow dr && dr.Dest && !dr.InHotZone && dr.Way.HasValue && dr.Way.Value.Reaches && !dr.Way.Value.IsPartial);
            bool movingTarget = !f.WorkApproach && (followStep || moveStep == GoalKind.Hunt);
            if (!hasFullInWindow && cur != null && cur.HasCompleteLocalDestPlan && MoveRunState.DestWalkKey(cur.Key)
                && !(st.CommitRunKey == cur.Key && st.CommitCat == MoveRunState.CatExplore)
                && (!f.AvoidFled || !AIWayLayer.Memory.HasFledSpots || rows.Exists(x => x.Kind == "continue" && !x.InHotZone)))
            {
                hasFullInWindow = (st.TryGetDestInfo(cur.Key, out int cx, out int cy, out _)
                        && !DestGlobalRules.TargetMoved(cx, cy, globalDestTile.x, globalDestTile.y, movingTarget))
                    || MoveRunState.DestWalkMatchesTarget(cur.Key, moveStep, f.WorkApproach, globalDestTile.x, globalDestTile.y);
            }
            int beforeDf = rows.Count;
            try
            {
                AIDestGlobalPath.PrepareAndAddRow(
                    server, player, f,
                    globalDestTile, globalDestLabel, hasFullInWindow,
                    cands, rows, cur?.Key ?? "", now, out destFarFacts);
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("dest global path: prepare failed", e); }
            if (rows.Count > beforeDf && moveStep != GoalKind.Hunt) RefreshMoveDangerRows(server, player, f, cands, rows);
            for (int ri = beforeDf; ri < rows.Count && ri < cands.Count; ri++)
            {
                var dfCand = cands[ri];
                var dfRow = rows[ri];
                if (moveStep != GoalKind.Hunt)
                {
                    AIApproachRules.RowEnemies(dfCand.hasTile, dfCand.tile, o, P.DangerTiles, out dfRow.EnemyDist, out dfRow.OneHitEnemy);
                    if (dfRow.EnemyDist >= 0f) dfRow.InBase = AIWayLayer.Memory.Home(dfCand.tile.x, dfCand.tile.y);
                }
            }
        }
        f.DestFar = destFarFacts;
        if (moveStep == GoalKind.Hunt && AIWayLayer.Memory.HasFledSpots)
        {
            var memHunt = AIWayLayer.Memory.Of();
            if (memHunt != null && memHunt.FledSpots.Count > 0)
            {
                bool huntGate = AIWayLayer.Memory.EvalGateFor(rows, f);
                var fpHunt = FightSpotParams.Default;
                for (int i = 0; i < cands.Count && i < rows.Count; i++)
                {
                    var c = cands[i];
                    if (c.kind != "grave" || !c.graveHasSafeStand) continue;
                    if (!(rows[i] is MoveRunRow gr) || !gr.OwnGrave) continue;
                    if (memHunt.HasActiveDangerAt(c.graveSafeStand.x, c.graveSafeStand.y, huntGate, now, fpHunt, out string hsWhy, out var hsSpot)
                        || memHunt.PeekDanger(o.pos.x, o.pos.z, c.graveSafeStand.x, c.graveSafeStand.y, huntGate, now, fpHunt, out hsWhy, out hsSpot, gr.Route))
                    {
                        gr.InHotZone = true;
                        gr.HotZoneWhy = hsWhy;
                        gr.HotZoneSpotId = hsSpot != null ? hsSpot.Id : -1;
                    }
                }
            }
        }
        AIApproachRules.FillStepEnemies(o, f, P);   // EnemyDist / OneHitNear as before, EnemyDistWay (R1 while careful), EnemyDistAware (R3)
        try { f.SeenCells = AITravel.ProgressBucketCount; } catch { }
        f.BlindPending = S._blindPending; f.BlindNote = S._blindNote ?? "";   // 못 본 곳 파기 (this build's search for the digs into ground not seen yet)
        f.BlindRoundFor = S._blindOpen && S._blindOpenSince >= 0f ? Time.realtimeSinceStartup - S._blindOpenSince : -1f;   // 호스트문채집 검수 2 N2: the round of the blind ends offering nothing yet, for how long
        // 설계 2-1 (PrevRoom) · 2-3 (나): the room the body stands in, and why the running exploration stands — as values
        try
        {
            if (areas == null) areas = AITravel.Areas(at);
            f.Room = AITravel.AreaId(areas?.AreaAt(at));
            if (cur is TravelSkill ts)
            {
                f.Standing = ts.Halted || ts.WaitingForExit;
                if (ts.HaltWhy == MoveHalt.Lost) AITravel.Areas(at, true);   // 2-3 7: the next look is made on an analysis from the cell stood on
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: room / halt facts failed", e); }
        if (followStep)
        {
            if (host.Known)
            {
                AIApproachRules.RowEnemies(true, new int2((int)math.round(host.X), (int)math.round(host.Y)), o, P.DangerTiles, out _, out bool targetOneHit);
                f.FollowTargetOneHitEnemy = targetOneHit;
                f.FollowTargetRangedHazard = HasUnguardedRangedHazardOnPath(server, player, new float2(o.pos.x, o.pos.z), new float2(host.X, host.Y), null, now, out string rhWhy);
                f.FollowTargetRangedWhy = rhWhy ?? "";
            }
            f.HostStillSeconds = 0f;
            if (host.Known && !host.IsAi)
            {
                f.HostStillSeconds = AITeammates.HostStillSeconds(now);
                f.HostStillSince = AITeammates.HostStillSince;
                f.NotifiedHostStillSince = run.NotifiedHostStillSince;
            }
            f.HostHuntBoss = host.HostHuntBoss;
            f.HostHuntMobile = host.HostHuntMobile;
            f.HostHuntWaiting = host.HostHuntWaiting;
            f.HostHuntAssistAllowed = host.HostHuntAssistAllowed;
            f.HostHuntSafeStand = host.HostHuntSafeStand;
            f.HostHuntStandKey = host.HostHuntStandKey ?? "";
            f.RunningHostWatch = cur is HostWatchSkill hw && host.Known && hw.Target == host.Entity;
        }
        else
        {
            f.SelfOpeningOwnGrave = IsAgentOpeningOwnGrave(AIAgent.Cur);
            if (!f.SelfOpeningOwnGrave
                && TryFindNearbyEscortPeerOpeningGrave(server, o.pos, P.PeerGraveWaitMaxDist, out string pgLabel))
            {
                f.PeerGraveBusy = true;
                f.PeerGraveLabel = pgLabel;
            }
        }
        // 커밋 5: a goto / home / grave step's facts — the destination (and why no walk goes there), the body's side of the base
        // plan, the wall blocks in the bag, the opened edge walls open now (바꿈 1), the bag sort owed after the grave (바꿈 2)
        if (destStep)
        {
            try
            {
                if (checkGotoTarget && gotoVerdict.HasCenter) { f.HasDest = true; f.DestX = gotoVerdict.CenterX; f.DestY = gotoVerdict.CenterY; f.DestLabel = gotoVerdict.Label; }
                else if (MoveDest(server, player, out int2 dt, out string dl)) { f.HasDest = true; f.DestX = dt.x; f.DestY = dt.y; f.DestLabel = dl; }
                if (!rows.Exists(x => x is MoveRunRow d && d.Dest))
                {
                    f.DestWhy = AIGoalFeatures.StallNote(server, player, Goal.kind) ?? "";
                    if (DestApproachOn) f.DestWhy = DestApproachDestWhy();
                }
                f.TidyOwed = MoveTidyOwed(run);
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: destination facts failed", e); }
        }
        if ((destStep || (followStep && host.Known && !host.Near))
            && cur is TunnelSkill tw && MoveRunState.DestWalkKey(tw.Key) && tw.PlanNow is TunnelPlan wp)
        {
            try
            {
                int near = MoveRunState.NearestRouteIndex(wp.path, AIEdge.StandTile(server, o.pos), out int nd);
                f.WalkLeft = near >= 0 && nd <= 2 ? wp.path.Count - 1 - near : wp.path.Count;
                f.WalkWallsLeft = wp.walls.Count;
                f.WallsMined = tw.WallsMined;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: running tunnel facts failed", e); }
        }
        else if ((destStep || (followStep && host.Known && !host.Near))
            && cur != null && cur.TryGetDestFarLeft(out int left))
        {
            f.WalkLeft = left;
            f.WalkWallsLeft = 0;
            f.WallsMined = 0;
            if (DestApproachOn)
            {
                if (run.DestFarBestKey != cur.Key)
                {
                    run.DestFarBestKey = cur.Key ?? "";
                    run.DestFarBestLeft = left;
                }
                else if (left <= run.DestFarBestLeft - 2)
                {
                    run.DestFarBestLeft = left;
                    if (TryGetActiveDestApproach(out var daSt))
                        NotifyDestApproachProgress(daSt.TargetKey);
                }
            }
            else
            {
                run.DestFarBestKey = "";
                run.DestFarBestLeft = -1;
            }
        }
        else if (!DestApproachOn || cur == null)
        {
            run.DestFarBestKey = "";
            run.DestFarBestLeft = -1;
        }
        var np = NoProgressNow; f.WatchStalled = np.Stalled; f.WatchTravelLike = np.TravelLike;
        // the member's failure memory and what it knows now (its map, the body, the window); the space of a cell; the destination's
        // 'no known way' judged in the decision window (no walk offered there)
        f.Way = AIWayLayer.Memory.Of(); f.WayNow = AIWayLayer.Memory.NowFor((at.X, at.Y), f.Room, now);
        f.RoomAt = (x, y) => { try { return areas != null ? AITravel.AreaId(areas.AreaAt(new AITravelRules.Cell(x, y))) : 0; } catch { return 0; } };
        f.DestJudged = (destStep || followStep) && f.HasDest && !rows.Exists(x => x is MoveRunRow dr && dr.Dest) && Math.Max(Math.Abs(f.DestX - at.X), Math.Abs(f.DestY - at.Y)) <= AIWindowLeg.Radius;

        try { f.Far = AIFarExplore.MoveFacts(server, player, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("far exploration: facts failed", e); }
        var activePre = AIMoveTacticClient.ActiveBlockForCurrent(now);
        if (activePre == MoveTacticBlock.DetourDry && graveTr == null)
            try { graveTr = new AITileReader(server); } catch { graveTr = null; }
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Kind == "explore" || r.Kind == "travel_turn")
                r.EntryDamageFloor = IsExitEntryDamageFloor(graveTr, r);
            else if (r is MoveRunRow mr && (mr.Dest || mr.DestFar) && mr.Route != null && mr.Route.Count > 0)
                mr.DestDamageFloorTiles = CountRouteDamageFloor(graveTr, mr.Route, out _, out _, includeUnsafe: true);
            else if (r.Kind == "continue" && r.Route != null && r.Route.Count > 0)
                f.RunningRouteHasDamageFloor = CountRouteDamageFloor(graveTr, r.Route, out _, out _, includeUnsafe: true) > 0;
        }
        bool waitGap = EvaluateMoveTacticBoundary(server, player, now, prepared, o, cands, rows, st, f, P, moveStep, followStep, meTile, ref graveTr);
        f.ActiveMoveTacticBlock = AIMoveTacticClient.ActiveBlockForCurrent(now);
        f.MoveTacticFledSpotId = AIMoveTacticClient.ActiveFledSpotIdForCurrent(now);
        if ((activePre == MoveTacticBlock.FledPush) != (f.ActiveMoveTacticBlock == MoveTacticBlock.FledPush))
            RefreshMoveDangerRows(server, player, f, cands, rows);
        f.MoveTacticBlockStartedAt = AIMoveTacticClient.ActiveBlockStartedAtForCurrent(now);
        f.MoveTacticFuseReplan = AIMoveTacticClient.IsFuseReplanActiveForCurrent(now);
        f.MoveTacticInFlight = AIMoveTacticClient.HasPendingForCurrent() || waitGap;
        f.MoveTacticBouncedKey = AIMoveTacticClient.ActiveBouncedKeyForCurrent(now);
        if (string.IsNullOrEmpty(f.MoveTacticBouncedKey))
            f.MoveTacticBouncedKey = st.LatestBouncedExitKey(now);
        var warpRow = new MoveRunRow();
        bool hasLocalDetour = false;
        foreach (var directRow in rows)
        {
            if (!(directRow is MoveRunRow direct) || !direct.Dest || direct.WarpDirectEst < 0) continue;
            warpRow.WarpDirectEst = direct.WarpDirectEst;
            warpRow.WarpDirectSeconds = direct.WarpDirectSeconds;
            warpRow.WarpDirectBlocked = direct.WarpDirectBlocked;
            hasLocalDetour = direct.OthersRound || direct.FledDetour;
            break;
        }
        if (!hasLocalDetour && hasApproachDest && TryGetActiveDestApproach(out var warpApproach) && warpApproach.WarpDirect.Dist > 0)
        {
            (warpRow.WarpDirectEst, warpRow.WarpDirectSeconds) = warpApproach.WarpDirect;
            warpRow.WarpDirectBlocked = false;
        }
        int2? warpTarget = f.DestinationTile;
        string farKey = null;
        if (f.Far != null && AIFarExplore.WarpTarget(out int2 farTile, out farKey)) warpTarget = farTile;
        if (warpTarget.HasValue && farKey == null && f.DestFar?.Kind == DestGlobalKind.Direct)
        {
            int remainingSteps = MoveRunState.IsDestFarKey(f.RunningKey) && f.WalkLeft > 0 ? f.WalkLeft : f.DestFar.Steps;
            foreach (var row in rows)
            {
                if (!(row is MoveRunRow far) || !far.DestFar || far.DestFarFrontier || far.DestSteps <= 0) continue;
                remainingSteps = far.DestSteps;
                break;
            }
            AIWarpRules.EstimateDirectFromGlobalSteps(AIBody.Pos(server, player).xz, (float2)warpTarget.Value, remainingSteps,
                out warpRow.WarpDirectEst, out warpRow.WarpDirectSeconds);
            warpRow.WarpDirectBlocked = false;
        }
        if (f.AllowsWarp(rows) && (AIWarpRuntime.TryUnlockRow(server, player, o, st, now, warpRow)
            || warpTarget.HasValue && (!followStep || f.HostAlive)
            && AIWarpRuntime.TryBuildWarpRow(server, player, warpTarget.Value, st, now, warpRow, f.DestFar?.IsFrontier == true, farKey)))
            rows.Add(warpRow);
        var d = st.Decide(rows, f, P);
        if (f.Far != null) AIFarExplore.Decided(d, server, player, now);
        foreach (var ed in d.EndsDone) if (ed.Dropped) AIPlayerSpikeMod.Log($"SCRIPT move end dropped (old {ed.Age:F0}s) {ed.Kind} {ed.HaltId}{(ed.Mine ? " own" : "")} area=move");

        SnapshotDestApproachForRun(run, o, false, f.ReplanPending);

        float prepMs = RecordScriptDecision(now, prepared, o, cands);

        run.Pick = d.Index >= 0 && d.Index < cands.Count ? cands[d.Index] : null; run.Row = d.Index >= 0 ? rows[d.Index] : null; run.Decision = d; run.Pending = true; run.Id = _reqId; run.Rev = Revision;
        run.LastBlindWaiting = f.BlindPending || MoveBlindRules.RoundWait(f.BlindRoundFor);
        S._msProgressing = IsMoveScriptActivelyProgressing();
        S._msProgressingGoalRev = AIGoals.GoalRevision;
        string stood = cur == null && run.IdleSince >= 0f ? $" stood={now - run.IdleSince:F2}s" : "";
        AIPlayerSpikeMod.Log($"DECISION #{_reqId} SCRIPT rule={d.Rule} pick={(run.Pick != null ? $"[{run.Pick.kind} {run.Pick.key}]" : d.Tidy ? "[bagtidy]" : "[none]")} tier={(d.Tier == "" ? "-" : d.Tier)} why='{d.Why}' trigger='{Trim(prepared.Trigger, 80)}' choices={cands.Count}"
            + $" similar={d.Similar} seed={d.Seed} draw={d.Draw} steps={st.StallSteps} excluded={st.ExcludedCount(now)} mem={d.MemSkips.Count} hp={o.health}/{o.maxHealth} hunger={o.hunger} room={f.Room} prev={st.PrevRoom} halt={(d.Halt == "" ? "-" : d.Halt)}{stood} running={(cur != null ? cur.Key : "-")} prep={prepMs:F1}ms area=move");
    }

    private static string MoveTacticApproachKey()
        => TryGetActiveDestApproach(out var da) ? $"{da.AreaId}:{da.TargetKey}" : "";

    private static void ReadMoveTacticMineStats(World server, Entity player, out bool canMine, out int pickDmg, out int pickDurPct)
    {
        ReadExploreDigCapability(server, player, out canMine, out pickDmg);
        pickDurPct = canMine ? 100 : 0;
        if (!canMine || server == null || !server.IsCreated || !server.EntityManager.Exists(player)) return;
        try
        {
            if (AIBody.CanHoldAt(server, player, true, out _, out _, out int slot, wall: true)
                && slot >= 0 && server.EntityManager.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var buf = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player, true);
                if (slot < buf.Length && buf[slot].objectID != ObjectID.None)
                {
                    int maxDur = AIGearState.MaxDurability(buf[slot]);
                    if (maxDur > 0)
                        pickDurPct = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 * buf[slot].amount / maxDur)));
                }
            }
        }
        catch { }
    }

    private static bool TryReadMoveTacticLiveSafety(
        World server, Entity player, float now,
        out int liveHp, out int liveMaxHp, out float2 livePos, out int2 liveTile,
        out bool hasThreat, out bool contHazard, out bool onDamageFloor)
    {
        liveHp = 0;
        liveMaxHp = 1;
        livePos = default;
        liveTile = default;
        hasThreat = false;
        contHazard = false;
        onDamageFloor = false;
        if (server == null || !server.IsCreated || !server.EntityManager.Exists(player)) return false;
        try
        {
            var em = server.EntityManager;
            float3 pos3 = AIBody.Pos(server, player);
            livePos = pos3.xz;
            liveTile = AIEdge.StandTile(server, pos3);
            liveHp = em.HasComponent<HealthCD>(player) ? em.GetComponentData<HealthCD>(player).health : 0;
            liveMaxHp = Math.Max(1, CombatScriptMyMaxHp(server, player));
            var sense = AICombatSense.Frame(server, player, now);
            hasThreat = CombatScriptHasAnyThreat(server, player, sense, now, forEntry: false);
            AITileReader tr = null;
            try { tr = new AITileReader(server); } catch { tr = null; }
            contHazard = AIContinuousHazard.IsPointInHazard(server, livePos, tr, useNonCombatRadius: true, checkWallOcclusion: true);
            onDamageFloor = AIContinuousHazard.IsTileDamageFloor(tr, liveTile.x, liveTile.y);
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadMoveTacticLiveBreachSafe(World server, Entity player, float now, out bool safe)
    {
        safe = false;
        if (!TryReadMoveTacticLiveSafety(server, player, now, out int hp, out int maxHp, out _, out _, out bool hasThreat, out bool contHaz, out _))
            return false;
        safe = AIMoveTactic.IsSafeForBreach(hp, maxHp, _inCombat || AICombatChoices.On, hasThreat, contHaz);
        return true;
    }

    private static bool IsExitEntryDamageFloor(AITileReader tr, MoveRow exitRow)
    {
        if (exitRow == null) return false;
        var layers = tr != null ? new List<TileCD>(8) : null;
        bool TileIsDmg(int2 p) => AITravel.KnownDamageFloor(p) || (tr != null && AIHoeFloor.IsUnsafeStandFloor(tr, p, layers));
        if (exitRow.Route != null)
            for (int i = 0; i < exitRow.Route.Count && i < 8; i++)
                if (TileIsDmg(exitRow.Route[i])) return true;
        if (TileIsDmg(new int2((int)math.round(exitRow.X), (int)math.round(exitRow.Y)))) return true;
        if (exitRow.Mouth != null)
        {
            for (int i = 0; i < exitRow.Mouth.Length; i++)
            {
                var m = exitRow.Mouth[i];
                var mp = new int2(m.x, m.y);
                if (TileIsDmg(mp)) return true;
                if (m.dir >= 0 && m.dir < AITravelRules.Directions.Length)
                {
                    var d = AITravelRules.Directions[m.dir];
                    for (int step = 1; step < 8; step++)
                    {
                        var np = new int2(mp.x + d.X * step, mp.y + d.Y * step);
                        if (TileIsDmg(np)) return true;
                        if (!AITravel.KnownWalkable(np)) break;
                    }
                }
            }
        }
        return false;
    }

    private static int CountRouteDamageFloor(AITileReader tr, IReadOnlyList<int2> route, out string kind, out int tickDmg, bool includeUnsafe = false)
    {
        kind = "";
        tickDmg = 0;
        if (route == null || route.Count == 0) return 0;
        var layers = includeUnsafe && tr != null ? new List<TileCD>(8) : null;
        int count = 0;
        for (int i = 0; i < route.Count; i++)
        {
            var pt = route[i];
            bool isDmg = AITravel.KnownDamageFloor(pt) || (tr != null && (includeUnsafe
                ? AIHoeFloor.IsUnsafeStandFloor(tr, pt, layers)
                : AIContinuousHazard.IsTileDamageFloor(tr, pt.x, pt.y)));
            if (!isDmg) continue;
            count++;
            if (kind == "" && tr != null && AIContinuousHazard.TryReadTileDamageFloorKind(tr, pt.x, pt.y, out string pk, out int ptd))
            {
                kind = pk;
                tickDmg = ptd;
            }
        }
        if (count > 0 && kind == "") { kind = "hazard"; tickDmg = 0; }
        return count;
    }

    private static int ScanExitDamageFloor(AITileReader tr, MoveRow exitRow, out string kind, out int tickDmg)
    {
        kind = "";
        tickDmg = 0;
        if (exitRow == null) return 0;
        if (exitRow.Route != null && exitRow.Route.Count > 0)
            return CountRouteDamageFloor(tr, exitRow.Route, out kind, out tickDmg);

        int count = 0;
        string foundKind = "";
        int foundTickDmg = 0;
        var seen = new HashSet<int2>();

        bool CheckTile(int2 p, out bool walkable)
        {
            bool isDmg = AITravel.KnownDamageFloor(p) || (tr != null && AIContinuousHazard.IsTileDamageFloor(tr, p.x, p.y));
            walkable = isDmg || AITravel.KnownWalkable(p);
            if (!seen.Add(p) || !isDmg) return isDmg;
            count++;
            if (foundKind == "" && tr != null && AIContinuousHazard.TryReadTileDamageFloorKind(tr, p.x, p.y, out string k, out int td))
            {
                foundKind = k;
                foundTickDmg = td;
            }
            return true;
        }

        CheckTile(new int2((int)math.round(exitRow.X), (int)math.round(exitRow.Y)), out _);
        if (exitRow.Mouth != null)
        {
            for (int i = 0; i < exitRow.Mouth.Length; i++)
            {
                var m = exitRow.Mouth[i];
                var mp = new int2(m.x, m.y);
                bool seenFloor = CheckTile(mp, out _);
                if (m.dir >= 0 && m.dir < AITravelRules.Directions.Length)
                {
                    var d = AITravelRules.Directions[m.dir];
                    int dryAfter = 0;
                    for (int step = 1; step < 8; step++)
                    {
                        var np = new int2(mp.x + d.X * step, mp.y + d.Y * step);
                        bool isDmg = CheckTile(np, out bool walk);
                        if (!walk) break;
                        if (isDmg) { seenFloor = true; dryAfter = 0; }
                        else if (seenFloor && ++dryAfter >= 2) break;
                    }
                }
            }
        }
        if (count > 0 && foundKind == "") { foundKind = "hazard"; foundTickDmg = 0; }
        kind = foundKind;
        tickDmg = foundTickDmg;
        return count;
    }

    private static void RefreshMoveDangerRows(World server, Entity player, MoveRunFacts f, List<AICandidate> cands, List<MoveRow> rows)
    {
        var pos = AIBody.Pos(server, player);
        var running = RunningWalkTarget(server, cands);
        foreach (var row in rows)
        {
            row.InHotZone = false; row.HotZoneSpotId = -1; row.HotZoneWhy = "";
        }
        AIWayLayer.Memory.MarkDangerRows(pos.x, pos.z, f.Now, f, cands, rows,
            exemptGoal: !f.AvoidFled, exemptNearDest: f.ExemptNearDest, allyX: f.HostX, allyY: f.HostY,
            runningDest: running, candTile: c => CandidateDangerTile(server, c));
        MarkUnguardedRangedDangerRows(server, player, f.Now, f, cands, rows,
            runningDest: running, candTile: c => CandidateDangerTile(server, c));
    }

    private static bool IsMoveHoe(AISkill skill)
        => skill is HoeFloorSkill && (skill.Key ?? "").StartsWith(MoveRunState.MoveHoeKeyHead, StringComparison.Ordinal);

    private static void StopMoveTacticSkill(World server, Entity player, float now, MoveTacticBlock block, string reason)
    {
        bool push = block == MoveTacticBlock.FledPush;
        if (push) CancelPendingChoices(reason);
        StepScriptDropPicks(reason);
        var cur = AIBody.Current;
        if (cur != null && cur.Status == SkillStatus.Running && server != null && server.IsCreated
            && (push ? cur.IsWalkSkill || MoveRunState.IsDestFarKey(cur.Key)
                || (cur.Key ?? "").StartsWith("dig:", StringComparison.Ordinal)
                || (cur is BreakSkill grave && (grave.IsGrave || (cur.Key ?? "").StartsWith("grave:", StringComparison.Ordinal)))
                : IsMoveHoe(cur)))
            AIBody.Stop(server, player, now, reason);
        if (push) AIDestGlobalPath.Invalidate();
        else MsRun.HoeWorld = null;
        MoveScriptWake(reason);
    }

    private static void ApplyMoveTactic(World server, Entity player, MoveTacticBlock block, int holdSec, int askId,
        int goalRev, bool fromBridge, string why, string bouncedKey, float now, List<int2> hoeTargets, int spotId)
    {
        Action abort = null;
        if (block == MoveTacticBlock.FledPush || block == MoveTacticBlock.HoeFloor)
            abort = () => StopMoveTacticSkill(server, player, Time.realtimeSinceStartup, block, "이동 경계 판정 중단");
        AIMoveTacticClient.ApplyBlock(block, holdSec, askId, goalRev, fromBridge, why, bouncedKey, now, hoeTargets, spotId, abort);
        if (block == MoveTacticBlock.FledPush)
        {
            MsRun.PushEntered = false;
            AIDestGlobalPath.Invalidate();
            if (MoveDest(server, player, out var tile, out _)) InvalidateMoveFledRound(tile);
        }
        if (block == MoveTacticBlock.BreachFloor) AIDestGlobalPath.Invalidate();
    }

    private static bool MoveDangerActive(World server, Entity player, int id, float now)
    {
        if (id < 0) return false;
        var foods = ReadLiveDangerFoods(server, player, out int hp, out int maxHp, out int pending, out float hotLeft, out _);
        return AIWayLayer.Memory.IsDangerSpotActiveNow(server, player, MbWho, id, now, hp, maxHp, pending, hotLeft, foods);
    }

    private static void UpdateMoveTactic(World server, Entity player, float now)
    {
        if (AIMoveTacticClient.ExpireDetourDryIfTimedOut(now)) MoveScriptWake("마른 우회 탐험 25초 상한 만료");
        if (AIMoveTacticClient.ExpireHoeFloorIfTimedOut(now))
        {
            MsRun.NeedObserveAfterHoe = true;
            AIDestGlobalPath.Invalidate();
            StopMoveTacticSkill(server, player, now, MoveTacticBlock.HoeFloor, "이동 바닥 괭이질 상한 25초 초과");
        }
        if (AIMoveTacticClient.ExpireFledPushIfTimedOut(now))
            StopMoveTacticSkill(server, player, now, MoveTacticBlock.FledPush, "fled_push 상한 20초 초과");
        if (AIMoveTacticClient.ExpireFledWaitIfTimedOut(now))
        {
            StepScriptDropPicks("도주 구역 대기 만료");
            MoveScriptWake("도주 구역 대기 상한 15초 초과");
        }
        var active = AIMoveTacticClient.ActiveBlockForCurrent(now);
        if (active != MoveTacticBlock.FledPush && active != MoveTacticBlock.FledWait) return;
        int id = AIMoveTacticClient.ActiveFledSpotIdForCurrent(now);
        if (MoveDangerActive(server, player, id, now))
        {
            if (active == MoveTacticBlock.FledWait || !AIWayLayer.Memory.TryGetFledSpotFacts(id, out var fl)) return;
            var pos = AIBody.Pos(server, player);
            var fp = AIPlanner.FightSpotParamsFor(MbWho);
            float dist = AIWayMemory.Dist(pos.x, pos.z, fl.X, fl.Y);
            if (dist <= fp.Tiles) MsRun.PushEntered = true;
            bool hasDest = MoveDest(server, player, out var tile, out _);
            bool arrived = hasDest && AIBody.TileOf(pos).Equals(tile);
            if (!arrived)
            {
                if (dist <= fp.Tiles + 2f) return;
                var route = RunningPlannedRoute(server, player, null, AIBody.Current);
                if (route != null && route.Count >= 2)
                {
                    float x = pos.x, y = pos.z;
                    foreach (var pt in route)
                    {
                        if (AIWayMemory.SegDist(x, y, pt.x, pt.y, fl.X, fl.Y) <= fp.Tiles) return;
                        x = pt.x; y = pt.y;
                    }
                }
                else if (!MsRun.PushEntered || (hasDest && AIWayMemory.SegDist(pos.x, pos.z, tile.x, tile.y, fl.X, fl.Y) <= fp.Tiles)) return;
            }
        }
        string reason = active == MoveTacticBlock.FledWait ? "fled_wait 위험 구역 해제·회복 문 개방" : "fled_push 도주 구역 통과 완료";
        AIMoveTacticClient.CancelActiveBlock(reason);
        StepScriptDropPicks(reason);
        MoveScriptWake(reason);
    }

    private static bool LiveFledPushSafe(World server, Entity player, int id, float now, int hp, int maxHp, bool threat, bool hazard)
    {
        if (!AIWayLayer.Memory.TryGetFledSpotFacts(id, out var fl)) return false;
        ReadMoveTacticHealCounts(server, player, maxHp, out int potions, out int foods);
        return AIMoveTactic.IsSafeForFledPush(fl.Flights, fl.Kind, fl.HadDown, Math.Max(0f, fl.DeferUntil - now),
            hp, maxHp, potions, foods, S._inCombat || AICombatChoices.On, threat, hazard);
    }

    private static void TryPollMoveTactic(World server, Entity player, float now)
    {
        int curGoalRev = AIGoals.GoalRevision;
        string curWorld = AIPlayerSpikeMod.WorldId ?? "";
        string curApproach = MoveTacticApproachKey();
        byte curAllowedMask = AIMoveTacticClient.LastAllowedMaskForCurrent();
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.DetourDry)
            && !AIMoveTacticClient.LastSnapForCurrent().DetourConfirmed
            && AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.DetourDry, now))
            curAllowedMask &= (byte)~AIMoveTactic.Bit(MoveTacticBlock.DetourDry);
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.BreachFloor)
            && (!TryReadMoveTacticLiveBreachSafe(server, player, now, out bool breachSafe) || !breachSafe))
        {
            curAllowedMask = (byte)(curAllowedMask & ~AIMoveTactic.Bit(MoveTacticBlock.BreachFloor));
        }
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.DigThrough))
        {
            ReadMoveTacticMineStats(server, player, out bool canMineNow, out _, out _);
            if (DestApproachWalkOnly || !canMineNow || AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.DigThrough, now))
                curAllowedMask = (byte)(curAllowedMask & ~AIMoveTactic.Bit(MoveTacticBlock.DigThrough));
        }
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.SkipExit)
            && string.IsNullOrEmpty(AIMoveTacticClient.PendingBouncedKeyForCurrent()))
        {
            curAllowedMask = (byte)(curAllowedMask & ~AIMoveTactic.Bit(MoveTacticBlock.SkipExit));
        }

        var hoeTargets = AIMoveTacticClient.PendingHoeTargetsForCurrent();
        int spotId = AIMoveTacticClient.PendingFledSpotIdForCurrent();
        if (spotId >= 0 && (!MoveDangerActive(server, player, spotId, now) || IsDangerWaitReported(spotId)))
        {
            AIMoveTacticClient.AbortForCurrent();
            MoveScriptWake("도주 구역 해제 또는 보고 완료");
            return;
        }
        int hp = 0, maxHp = 0;
        bool threat = false, hazard = false, damage = false;
        bool live = (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.HoeFloor)
            || AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.FledPush))
            && TryReadMoveTacticLiveSafety(server, player, now, out hp, out maxHp, out _, out _, out threat, out hazard, out damage);
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.HoeFloor)
            && (!live || threat || hazard || damage || Goal.kind == GoalKind.Hunt || hoeTargets == null || hoeTargets.Count == 0
                || !AIHoeFloor.HasWorkingHoe(server, player) || AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.HoeFloor, now)))
            curAllowedMask &= (byte)~AIMoveTactic.Bit(MoveTacticBlock.HoeFloor);
        if (AIMoveTactic.HasBlock(curAllowedMask, MoveTacticBlock.FledPush)
            && (!live || damage || !LiveFledPushSafe(server, player, spotId, now, hp, maxHp, threat, hazard)
                || AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.FledPush, now)))
            curAllowedMask &= (byte)~AIMoveTactic.Bit(MoveTacticBlock.FledPush);
        if (spotId < 0 || AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.FledWait, now))
            curAllowedMask &= (byte)~AIMoveTactic.Bit(MoveTacticBlock.FledWait);

        if (!AIMoveTacticClient.Poll(
            curGoalRev, curWorld, curApproach, curAllowedMask,
            S._inCombat || AICombatChoices.On, S._wasDown, now,
            out var outcome, out var block, out int holdSec, out int askId, out string why,
            out string bouncedKey, out var lastSnap))
            return;

        if (outcome == MoveTacticBook.ReplyOutcome.Accepted)
        {
            ApplyMoveTactic(server, player, block, holdSec, askId, curGoalRev, fromBridge: true, why, bouncedKey, now, hoeTargets, spotId);
            MoveScriptWake("이동 경계 판정 적용(" + MoveTacticJson.BlockToWire(block) + ")");
        }
        else if (outcome == MoveTacticBook.ReplyOutcome.FailedFallback && AIMoveTacticClient.CanUseFallback(now))
        {
            var fb = AIMoveTactic.PickFallbackBlock(in lastSnap, curAllowedMask);
            if (fb != MoveTacticBlock.None)
            {
                AIMoveTacticClient.NoteFallbackUsed(now);
                ApplyMoveTactic(server, player, fb, MoveTacticBook.DefaultHoldSeconds, askId, curGoalRev, fromBridge: false, "fallback:" + why, bouncedKey, now, hoeTargets, spotId);
                MoveScriptWake("이동 경계 폴백 적용(" + MoveTacticJson.BlockToWire(fb) + ")");
            }
        }
    }

    private static bool ScanMoveHoeTargets(World server, Entity player, AITileReader tr, List<MoveRow> rows,
        HashSet<MoveRow> blocked, MoveRunFacts f, string bouncedKey, int otherDryExits,
        out List<int2> targets, out int hoeSize, out int durPct)
    {
        targets = null; hoeSize = 0; durPct = 0;
        if (!AIHoeFloor.BestHoe(server, player, out _, out int slot, out int size, out bool resizable)) return false;
        hoeSize = size;
        var bag = server.EntityManager.GetBuffer<ContainedObjectsBuffer>(player, true);
        int maxDur = AIGearState.MaxDurability(bag[slot]);
        durPct = maxDur > 0 ? Math.Min(100, Math.Max(0, (int)Math.Round(100.0 * bag[slot].amount / maxDur))) : 100;
        if (tr == null || !tr.Ok) return true;
        var me = AIBody.Pos(server, player);
        var layers = new List<TileCD>(8);
        var map = AIHoeFloor.ReadTileMap(server);
        var segment = new List<int2>();
        int nonNaturalOnSegment = 0;
        bool Scan(IReadOnlyList<int2> path, int limit)
        {
            if (path == null) return false;
            int dry = 0;
            for (int i = 0; i < path.Count && i < limit; i++)
            {
                var t = path[i];
                if (math.distance(me.xz, (float2)t) > 14f || !AIVision.CanSee(me, (float2)t)) break;
                tr.Read(t, out var cell);
                if (!AIHoeFloor.IsUnsafeStandFloor(tr, t, layers) && !(cell.HasWater && !cell.HasBridge)
                    && !AIContinuousHazard.IsTileHazardous(server, tr, t.x, t.y))
                {
                    if ((segment.Count > 0 || nonNaturalOnSegment > 0) && ++dry >= 2) break;
                    continue;
                }
                dry = 0;
                if (!AIHoeFloor.TryNaturalFloorAt(server, tr, map, t, out _, out _, out _, out bool immune)
                    || immune || (cell.HasWater && !cell.HasBridge)
                    || AIContinuousHazard.IsTileInHazard(server, t.x, t.y, tr, useNonCombatRadius: true, checkWallOcclusion: true))
                    nonNaturalOnSegment++;
                else if (!segment.Contains(t)) segment.Add(t);
            }
            return segment.Count > 0 || nonNaturalOnSegment > 0;
        }
        bool ScanExit(MoveRow exit)
        {
            if (exit.Mouth != null)
                foreach (var m in exit.Mouth)
                {
                    if (m.dir < 0 || m.dir >= AITravelRules.Directions.Length) continue;
                    var dir = AITravelRules.Directions[m.dir];
                    var mouth = new List<int2>(8);
                    for (int i = 0; i < 8; i++)
                    {
                        var next = new int2(m.x + i * dir.X, m.y + i * dir.Y);
                        mouth.Add(next);
                        if (i > 0 && !AITravel.KnownWalkable(next)) break;
                    }
                    if (Scan(mouth, 8)) return true;
                }
            return Scan(exit.Route, 8) || Scan(new[] { new int2((int)Math.Round(exit.X), (int)Math.Round(exit.Y)) }, 1);
        }
        foreach (var row in rows)
            if (row is MoveRunRow mr && (mr.Dest || mr.DestFar) && !mr.InHotZone && !blocked.Contains(row) && Scan(row.Route, 16)) break;
        if (segment.Count == 0 && nonNaturalOnSegment == 0)
        {
            MoveRow nearest = null;
            float best = float.MaxValue;
            foreach (var r in rows)
            {
                if ((r.Kind != "explore" && r.Kind != "travel_turn") || blocked.Contains(r) || r.InHotZone) continue;
                if (!string.IsNullOrEmpty(bouncedKey) && r.ExKey == bouncedKey && ScanExit(r)) break;
                if (otherDryExits != 0 || r.DeadEnd || r.Entrance) continue;
                float score = f.HasDest ? AIWayMemory.Dist(r.X, r.Y, f.DestX, f.DestY) : AIWayMemory.Dist(r.X, r.Y, me.x, me.z);
                if (score < best) { nearest = r; best = score; }
            }
            if (nearest != null && segment.Count == 0 && nonNaturalOnSegment == 0) ScanExit(nearest);
        }
        if (nonNaturalOnSegment > 0 || segment.Count == 0) return true;
        var set = new HashSet<int2>(segment);
        int2 lo = segment[0], hi = segment[0];
        foreach (var t in segment) { lo = math.min(lo, t); hi = math.max(hi, t); }
        var region = AIHoeFloor.ReadRegion(server, player, lo, hi, size);
        var ctx = new HoeFloorPressCtx { FilterItemId = 0, MaxGain = -1, InArea = set.Contains };
        var zones = TunnelSkill.ExtraAvoidZonesNowFor(server, player, f.DestinationTile);
        var occupied = AIObjects.BlockedInView(server, player, out _);
        var obstacles = occupied == null ? new HashSet<int2>() : new HashSet<int2>(occupied);
        bool hasSafeStand = false;
        foreach (var t in segment)
        {
            if (!AIHoeFloor.ChooseAt(region, t, size, resizable, ctx).Found) return true;
            if (hasSafeStand) continue;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    int2 n = t + new int2(dx, dy);
                    if (AIHoeFloor.InFledZone(n, zones)) obstacles.Add(n);
                }
            if (AIHoeFloor.HasSafeStand(server, player, tr, me, t, obstacles, AIEdge.ShutDoorsNear(server, t, 1)))
                hasSafeStand = true;
        }
        // The scan visits blocking tiles in walking order, starting on the body's side.
        if (hasSafeStand) targets = segment;
        return true;
    }

    private static int FindMoveFledBoundary(List<MoveRow> rows, MoveRunFacts f, MoveRunParams p, MoveScriptRun run,
        float now, bool gate, HashSet<MoveRow> blocked, out bool firstLayer)
    {
        firstLayer = false;
        if (f.Way == null || f.Way.FledSpots.Count == 0 || !f.AvoidFled || f.FollowBossSafety) return -1;
        int id = run.LastFledDetourSpotId;
        bool direct = false, openExit = false;
        int exitId = -1;
        var fp = f.FightSpotParams ?? FightSpotParams.Default;
        foreach (var r in rows)
        {
            var mr = r as MoveRunRow;
            bool exit = r.Kind == "explore" || r.Kind == "travel_turn";
            if (exit || r.Kind == "farwalk" || (r.Kind == "dig" && mr?.Dest != true))
            {
                var v = f.Way.PeekFled(WayChooser.Code, f.HasDest && f.Step != GoalKind.Follow, f.X, f.Y, r.X, r.Y, gate, now, fp, out _, r.Route,
                    hasExemptDest: f.ExemptNearDest, exemptDestX: f.HostX, exemptDestY: f.HostY, exemptNearDest: f.ExemptNearDest);
                if (v.Skip) blocked.Add(r);
                if (r.Entrance || r.DeadEnd) continue;
                if (exit && v.Skip && exitId < 0) exitId = v.Rec.Id;
                if (v.Skip) continue;
                if (f.Step != GoalKind.Follow) openExit |= exit;
                else if ((exit || r.Kind == "dig") && !r.InHotZone && !r.EntryDamageFloor
                    && !run.St.Excluded(r.ExKey, now) && mr?.Explosive != true && mr?.WayLost != true
                    && (exit || !f.DestWalkOnly || r.WalkOnly))
                    openExit = true;
                continue;
            }
            if (r.Kind == "grave")
            {
                if (f.Step != GoalKind.Grave || !r.Progress) continue;
            }
            else if (mr?.Dest != true && mr?.DestFar != true && r.Kind != "continue") continue;
            if (r.InHotZone)
            {
                blocked.Add(r);
                if (id < 0) id = r.HotZoneSpotId;
            }
            else if (r.Kind == "continue")
            {
                bool followingExit = f.Step == GoalKind.Follow && (f.RunningKey ?? "").StartsWith("travel:", StringComparison.Ordinal);
                if (!r.GraveHazard && (followingExit || r.Progress || (MoveRunState.IsDestFarKey(f.RunningKey)
                    && f.DestFar?.Kind == DestGlobalKind.Direct))) direct = true;
            }
            else if (mr != null && !mr.Explosive && !run.St.Excluded(mr.ExKey, now))
            {
                // A replacement route still needs the extra-step and wall checks below.
                if ((mr.Dest && !mr.FledDetour) || (mr.DestFar && !mr.DestFarFrontier)) direct = true;
            }
        }
        if (!f.HasDest && !openExit && id < 0) id = exitId;
        if (f.DestFar?.Kind == DestGlobalKind.ZoneShut)
        {
            if (f.Step == GoalKind.Follow && openExit) return -1;
            if (id < 0 && !direct) id = f.DestFar.ZoneShutSpotId;
        }
        firstLayer = AIMoveTactic.CanBypassFledBoundary(direct, id >= 0 && f.DestFar?.Kind == DestGlobalKind.Searching,
            run.LastFledDetourUsed, run.LastFledPlainSteps, run.LastFledDetourSteps, run.LastFledDetourWalls, p.BreakMaxWalls);
        return id;
    }

    private static bool EvaluateMoveTacticBoundary(
        World server, Entity player, float now, Preparation prepared, AIObservation o,
        List<AICandidate> cands, List<MoveRow> rows, MoveRunState st, MoveRunFacts f, MoveRunParams P,
        GoalKind moveStep, bool followStep, int2 meTile, ref AITileReader tr)
    {
        UpdateMoveTactic(server, player, now);
        bool followDest = followStep && f.HostKnown && !f.HostNear
            && (!f.HostVisible || st.FollowVisibleNeedsDest(rows, f.HostVisible, f.HostKey, f.RunningKey, f.DestWalkOnly, now, P));
        if ((followStep && (!followDest || f.FollowBossSafety || f.FollowOneHit(rows) || f.FollowTargetRangedHazard)) || S._inCombat || AICombatChoices.On || S._wasDown || f.ReplanPending) return false;
        if (AIMoveTacticClient.ActiveBlockForCurrent(now) != MoveTacticBlock.None) return false;
        if (AIMoveTacticClient.HasPendingForCurrent()) return false;

        var run = MsRun;
        var blocked = new HashSet<MoveRow>();
        bool gate = f.Way != null && f.Way.FledSpots.Count > 0 && AIWayLayer.Memory.EvalGateFor(rows, f);
        int fledId = FindMoveFledBoundary(rows, f, P, run, now, gate, blocked, out bool firstLayer);
        st.PruneHazardHits(now, f.X, f.Y);
        int travelBounces = st.HazardExitBounceCount(now, out float exitWinSec, out string bouncedKey);
        int pathBounces = st.HazardPathBounceCount(now, out float pathWinSec);
        bool reported = fledId >= 0 && IsDangerWaitReported(fledId);
        if (firstLayer && fledId >= 0 && !reported && travelBounces == 0 && pathBounces == 0) return false;
        FledFacts fled = null;
        bool fledZoneBlocked = !firstLayer && !reported && fledId >= 0 && AIWayLayer.Memory.TryGetFledSpotFacts(fledId, out fled);
        bool prevFailed = AIMoveTacticClient.HasRecentFailure(now, out var prevFailedBlock, out string prevFailedWhy);
        st.PreviewBoundaryFlags(rows, f, P, out bool wallCapStalled, out bool oscImminent);
        if (!fledZoneBlocked && !prevFailed && travelBounces < 1 && pathBounces < 1 && !wallCapStalled && !oscImminent)
            return false;

        if (tr == null) try { tr = new AITileReader(server); } catch { tr = null; }
        int liveHp = Math.Max(0, o.health);
        int liveMaxHp = Math.Max(1, o.maxHealth);
        float2 livePos = o.pos.xz;
        int2 liveTile = meTile;
        bool liveThreat = f.EnemyDist >= 0f && f.EnemyDist <= P.DangerTiles;
        bool liveContHaz = false;
        bool liveOnDmgFloor = false;
        if (TryReadMoveTacticLiveSafety(server, player, now, out int lHp, out int lMaxHp, out float2 lPos, out int2 lTile, out bool lThreat, out bool lCont, out bool lDmg))
        {
            liveHp = Math.Max(0, lHp);
            liveMaxHp = Math.Max(1, lMaxHp);
            livePos = lPos;
            liveTile = lTile;
            liveThreat = lThreat;
            liveContHaz = lCont;
            liveOnDmgFloor = lDmg;
            st.PruneHazardHits(now, livePos.x, livePos.y);
            travelBounces = st.HazardExitBounceCount(now, out exitWinSec, out bouncedKey);
            pathBounces = st.HazardPathBounceCount(now, out pathWinSec);
            if (!fledZoneBlocked && !prevFailed && travelBounces < 1 && pathBounces < 1 && !wallCapStalled && !oscImminent)
                return false;
        }
        else
        {
            liveOnDmgFloor = AIContinuousHazard.IsTileDamageFloor(tr, liveTile.x, liveTile.y);
            liveContHaz = AIContinuousHazard.IsPointInHazard(server, livePos, tr, useNonCombatRadius: true, checkWallOcclusion: true);
        }
        if (liveOnDmgFloor || liveContHaz || tr == null || !tr.Ok
            || AIHoeFloor.IsUnsafeStandFloor(tr, liveTile, new List<TileCD>(8))) return false;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Kind == "explore" || r.Kind == "travel_turn")
                r.EntryDamageFloor = IsExitEntryDamageFloor(tr, r);
            else if (r is MoveRunRow mr && (mr.Dest || mr.DestFar) && mr.Route != null && mr.Route.Count > 0)
                mr.DestDamageFloorTiles = CountRouteDamageFloor(tr, mr.Route, out _, out _, includeUnsafe: true);
            else if (r.Kind == "continue" && r.Route != null && r.Route.Count > 0)
                f.RunningRouteHasDamageFloor = CountRouteDamageFloor(tr, r.Route, out _, out _, includeUnsafe: true) > 0;
        }

        ReadMoveTacticHealCounts(server, player, liveMaxHp, out int potions, out int healFoods);
        ReadMoveTacticMineStats(server, player, out bool canMine, out int pickDmg, out int pickDurPct);

        bool digPresent = false, digExplosive = false, digToolShort = false;
        int digSteps = 0, digWalls = 0, digEstHits = 0, digFloorTiles = 0;
        bool floorPresent = false;
        string floorKind = "";
        int floorTiles = 0, floorTickDmg = 0, floorRouteSteps = 0;
        bool hasGlobalDryDetour = false, hasLocalFullDryDetour = false;
        int globalDryDetourSteps = int.MaxValue;

        for (int i = 0; i < rows.Count && i < cands.Count; i++)
        {
            if (!(rows[i] is MoveRunRow mr) || blocked.Contains(mr) || mr.InHotZone) continue;
            var c = cands[i];
            if (mr.Dest && mr.FledDetour && mr.Way.HasValue && mr.Way.Value.Reaches && !mr.Way.Value.IsPartial
                && mr.DestDamageFloorTiles == 0 && mr.DestWalls <= P.BreakMaxWalls)
                hasLocalFullDryDetour = true;
            if (mr.Dest || (mr.Kind == "dig" && !digPresent))
            {
                TunnelPlan plan = null;
                if (prepared != null && prepared.Context != null && prepared.Context.Plans != null)
                {
                    long key = ((long)c.tile.x << 32) ^ (uint)c.tile.y;
                    if (c.digWalkOnly && prepared.Context.Plans.TryGetValue(WalkOnlyKey(key), out var wp)) plan = wp.plan;
                    else if (c.digAvoidExplosive && prepared.Context.Plans.TryGetValue(NoExplosiveKey(key), out var np)) plan = np.plan;
                    else if (prepared.Context.Plans.TryGetValue(key, out var dp)) plan = dp.plan;
                }
                int wCnt = mr.Way.HasValue ? mr.Way.Value.KnownWalls.Total : (mr.DestWalls >= 0 ? mr.DestWalls : (plan != null ? plan.walls.Count : 0));
                int sCnt = mr.Route != null && mr.Route.Count > 0 ? mr.Route.Count
                    : mr.Way.HasValue ? mr.Way.Value.KnownTiles
                    : (mr.DestSteps >= 0 ? mr.DestSteps : (plan != null ? plan.path.Count : 0));
                string rFloorKind = "";
                int rFloorTickDmg = 0;
                int rFloorTiles = mr.Route != null && mr.Route.Count > 0
                    ? CountRouteDamageFloor(tr, mr.Route, out rFloorKind, out rFloorTickDmg)
                    : (plan != null ? plan.damageFloorTiles : 0);
                if (rFloorTiles > 0 && rFloorKind == "") { rFloorKind = "hazard"; rFloorTickDmg = 0; }
                if (!digPresent || mr.Dest)
                {
                    digPresent = sCnt > 0 || wCnt > 0;
                    digSteps = sCnt;
                    digWalls = wCnt;
                    digEstHits = plan != null && mr.Route == plan.path ? plan.totalHits : (wCnt > 0 ? wCnt * 3 : 0);
                    digFloorTiles = rFloorTiles;
                    digExplosive = mr.Explosive || c.digExplosive;
                    digToolShort = c.toolShort || !canMine || AIOutcomes.ToolShortText(f.DestWhy) || (plan != null && plan.partial && AIOutcomes.ToolShortText(plan.frontWords));
                }
                if (rFloorTiles > 0 && (!floorPresent || mr.Dest))
                {
                    floorPresent = true;
                    floorTiles = rFloorTiles;
                    floorRouteSteps = sCnt;
                    floorKind = rFloorKind;
                    floorTickDmg = rFloorTickDmg;
                }
            }
            else if (mr.DestFar && !st.Excluded(mr.ExKey, now))
            {
                string dfKind = "";
                int dfTick = 0;
                int dfFloor = mr.Route != null && mr.Route.Count > 0
                    ? CountRouteDamageFloor(tr, mr.Route, out dfKind, out dfTick)
                    : mr.DestDamageFloorTiles;
                int dfSteps = mr.Route != null && mr.Route.Count > 0 ? mr.Route.Count : mr.DestSteps;
                if (dfFloor == 0 && mr.DestDamageFloorTiles == 0 && !mr.DestFarFrontier && dfSteps > 0 && dfSteps < globalDryDetourSteps)
                {
                    globalDryDetourSteps = dfSteps;
                    hasGlobalDryDetour = true;
                }
                else if (dfFloor > 0 && !floorPresent)
                {
                    floorPresent = true;
                    floorTiles = dfFloor;
                    floorRouteSteps = Math.Max(0, dfSteps);
                    floorKind = dfKind != "" ? dfKind : "hazard";
                    floorTickDmg = dfTick;
                }
            }
        }

        if (!floorPresent && !string.IsNullOrEmpty(bouncedKey))
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if ((r.Kind == "explore" || r.Kind == "travel_turn") && r.ExKey == bouncedKey && !blocked.Contains(r))
                {
                    int ft = ScanExitDamageFloor(tr, r, out string ek, out int etd);
                    if (ft > 0)
                    {
                        floorPresent = true;
                        floorTiles = ft;
                        floorKind = ek;
                        floorTickDmg = etd;
                        floorRouteSteps = r.Path > 0 ? r.Path : (r.GateSteps >= 0 ? r.GateSteps + Math.Max(0, r.ToHead) : 0);
                    }
                    break;
                }
            }
        }

        var exits = st.PreviewDetourDryExits(rows, f, P, gate, bouncedKey, blocked.Contains);
        int otherDryExits = exits.OtherDryExits;
        bool hasExitDryDetour = exits.HasExitDetour;
        int exitDryDetourSteps = exits.BestEstSteps;
        float goalDist = f.HasDest ? (float)Math.Sqrt((livePos.x - f.DestX) * (livePos.x - f.DestX) + (livePos.y - f.DestY) * (livePos.y - f.DestY)) : 0f;
        bool confirmed = hasGlobalDryDetour || hasLocalFullDryDetour;
        bool detourPresent = confirmed || (!fledZoneBlocked && string.IsNullOrEmpty(bouncedKey) && hasExitDryDetour);
        int detourSteps = hasGlobalDryDetour ? globalDryDetourSteps : hasLocalFullDryDetour ? run.LastFledDetourSteps
            : detourPresent ? exitDryDetourSteps : 0;
        int baseSteps = hasLocalFullDryDetour ? run.LastFledPlainSteps
            : floorPresent && floorRouteSteps > 0 ? floorRouteSteps : (int)Math.Round(goalDist);
        int hoeSize = 0, hoeDur = 0;
        List<int2> hoeTargets = null;
        bool hasHoe = false;
        if (moveStep != GoalKind.Hunt && Goal.kind != GoalKind.Hunt)
            hasHoe = ScanMoveHoeTargets(server, player, tr, rows, blocked, f, bouncedKey, otherDryExits,
                out hoeTargets, out hoeSize, out hoeDur);

        var snap = new MoveTacticSnapshot
        {
            Member = AIAgent.Cur?.Id ?? "",
            World = AIPlayerSpikeMod.WorldId ?? "",
            GoalRev = AIGoals.GoalRevision,
            LimitMs = MoveTacticBook.RequestLimitMs,
            GoalKind = moveStep.ToString().ToLowerInvariant(),
            GoalLabel = f.DestLabel ?? "",
            GoalDist = goalDist,
            GoalWalkOnly = f.DestWalkOnly,
            MeHp = liveHp,
            MeMaxHp = liveMaxHp,
            MeHpPct = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 * liveHp / liveMaxHp))),
            MePotions = potions,
            MeHealFoods = healFoods,
            MePickDmg = pickDmg,
            MePickDurPct = pickDurPct,
            MeCanMine = canMine,
            MeHasHoe = hasHoe, MeHoeSize = hoeSize, MeHoeDurPct = hoeDur,
            HoePresent = hoeTargets != null, HoeTiles = hoeTargets?.Count ?? 0,
            HoeEstPresses = hoeTargets == null ? 0 : Math.Max(1, (int)Math.Ceiling(hoeTargets.Count / (double)Math.Max(1, hoeSize))),
            FloorBreachDmg = floorTiles * floorTickDmg,
            DetourConfirmed = confirmed,
            FledPresent = fledZoneBlocked, FledSpotId = fledZoneBlocked ? fledId : -1,
            FledFlights = fled?.Flights ?? 0, FledKind = fled?.Kind ?? CombatFleeCause.None,
            FledHadDown = fled?.HadDown ?? false, FledGateOpen = gate,
            FledDeferLeftSec = fledZoneBlocked ? Math.Max(0f, fled.DeferUntil - now) : 0f,
            FledDistToBase = fledZoneBlocked ? AIWayMemory.Dist(fled.X, fled.Y, AIBase.BaseTile.x, AIBase.BaseTile.y) : 0f,
            FloorPresent = floorPresent,
            FloorKind = floorKind,
            FloorTiles = floorTiles,
            FloorTickDmg = floorTickDmg,
            FloorRouteSteps = floorRouteSteps,
            DetourPresent = detourPresent,
            DetourSteps = detourSteps,
            DetourExtraSteps = detourPresent ? Math.Max(0, detourSteps - baseSteps) : 0,
            DetourFloorTiles = 0,
            DigPresent = digPresent,
            DigSteps = digSteps,
            DigWalls = digWalls,
            DigWallCap = P.BreakMaxWalls,
            DigEstHits = digEstHits,
            DigFloorTiles = digFloorTiles,
            DigExplosive = digExplosive,
            OtherDryExits = otherDryExits,
            RecentBounces = Math.Max(travelBounces, pathBounces),
            RecentWindowSec = travelBounces >= pathBounces ? exitWinSec : pathWinSec,
            PrevBlock = prevFailed ? prevFailedBlock : MoveTacticBlock.None,
            PrevFailedWhy = prevFailed ? prevFailedWhy : "",
        };

        var trig = AIMoveTactic.CheckTrigger(in snap, travelBounces, pathBounces, wallCapStalled, oscImminent, prevFailed, fledZoneBlocked);
        if (trig == MoveTacticTrigger.None) return false;

        byte allowedMask = AIMoveTactic.ComputeAllowedMask(
            in snap, inCombat: S._inCombat || AICombatChoices.On, hasThreat: liveThreat, contPointHazard: liveContHaz,
            toolShort: digToolShort, hasBouncedExit: !string.IsNullOrEmpty(bouncedKey),
            digThroughFailedRecently: AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.DigThrough, now),
            hoeFloorFailedRecently: AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.HoeFloor, now),
            fledPushFailedRecently: AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.FledPush, now),
            fledWaitFailedRecently: AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.FledWait, now),
            detourDryFailedRecently: AIMoveTacticClient.HasRecentBlockFailure(MoveTacticBlock.DetourDry, now));
        snap.Trigger = trig;
        snap.AllowedMask = allowedMask;

        bool canApplyReplanUpper = f.WorkApproach || now - st.LastReplanAt >= P.ReplanGapSeconds;
        int allowedCount = AIMoveTactic.CountBlocks(allowedMask);
        if (allowedCount == 1)
        {
            var only = AIMoveTactic.FirstBlock(allowedMask);
            if (only == MoveTacticBlock.ReplanUpper && !canApplyReplanUpper) return false;
            ApplyMoveTactic(server, player, only, MoveTacticBook.DefaultHoldSeconds, 0, AIGoals.GoalRevision, fromBridge: false, "single-allowed", bouncedKey, now, hoeTargets, snap.FledSpotId);
            return false;
        }

        var askGate = AIMoveTacticClient.CheckAskGate(AIGoals.GoalRevision, liveTile.x, liveTile.y, f.HasDest, goalDist, now);
        if (askGate == MoveTacticAskGate.Allowed)
        {
            AIMoveTacticClient.TryRequest(AIGoals.GoalRevision, AIPlayerSpikeMod.WorldId ?? "", MoveTacticApproachKey(), liveTile.x, liveTile.y, f.HasDest, goalDist, trig, allowedMask, in snap, bouncedKey, now, hoeTargets);
            return false;
        }
        if (askGate == MoveTacticAskGate.FuseSameSpot || askGate == MoveTacticAskGate.FuseNoProgress)
        {
            if (!canApplyReplanUpper && !AIMoveTacticClient.CanBypassReplanGapForFuse(AIGoals.GoalRevision)) return false;
            string fuseWhy = askGate == MoveTacticAskGate.FuseSameSpot ? "fuse-same-spot" : "fuse-no-progress";
            ApplyMoveTactic(server, player, MoveTacticBlock.ReplanUpper, MoveTacticBook.DefaultHoldSeconds, 0, AIGoals.GoalRevision, fromBridge: false, fuseWhy, bouncedKey, now, hoeTargets, snap.FledSpotId);
            return false;
        }
        if (askGate == MoveTacticAskGate.WaitGap)
            return !AIMoveTacticClient.HasPendingForCurrent();
        if (askGate == MoveTacticAskGate.BridgeOffline && AIMoveTacticClient.CanUseFallback(now))
        {
            var fb = AIMoveTactic.PickFallbackBlock(in snap, allowedMask);
            if (fb != MoveTacticBlock.None)
            {
                if (fb == MoveTacticBlock.ReplanUpper && !canApplyReplanUpper) return false;
                AIMoveTacticClient.NoteFallbackUsed(now);
                ApplyMoveTactic(server, player, fb, MoveTacticBook.DefaultHoldSeconds, 0, AIGoals.GoalRevision, fromBridge: false, "offline-fallback", bouncedKey, now, hoeTargets, snap.FledSpotId);
            }
        }
        return false;
    }

    private static void SnapshotDestApproachForRun(MoveScriptRun run, AIObservation o, bool partial, bool replanPending)
    {
        if (TryGetActiveDestApproach(out var approachState))
        {
            run.ApproachNoCloser = !partial && !replanPending && AIDestApproachRules.IsNoCloserExhausted(approachState);
            run.ApproachElapsed = approachState.NoCloserElapsed;
            run.ApproachBestDist = approachState.BestDist;
            run.ApproachDistNow = math.distance(o.pos.xz, new float2(approachState.X, approachState.Y));
            run.ApproachTargetKey = approachState.TargetKey ?? "";
        }
        else
        {
            run.ApproachNoCloser = false;
            run.ApproachElapsed = 0f;
            run.ApproachBestDist = -1f;
            run.ApproachDistNow = -1f;
            run.ApproachTargetKey = "";
        }
    }

    private static void MoveScriptApply(World server, Entity player, float now)
    {
        if (!_msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.Pending) return;
        run.Pending = false;
        var c = run.Pick; var d = run.Decision; var row = run.Row; run.Pick = null;
        if (run.Rev != Revision || !MoveScriptGoal) { run.PeerGraveWaiting = false; if (d != null && d.Replan) run.St?.CancelPendingReplan(); ClearUnappliedCommit(run.St, c); AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (the goal changed before it was applied) area=move"); _needCall = true; _needReason = "이동탐험 스크립트 선택 버림(목표가 바뀜)"; return; }
        if (!MoveScriptInCharge || StepScriptBlockedByCombat)
        {
            run.PeerGraveWaiting = false;
            if (d != null && d.Replan) run.St?.CancelPendingReplan();
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (no longer in charge before apply) area=move");
            if (!StepScriptBlockedByCombat && !S._inCombat) { _needCall = true; _needReason = "이동탐험 스크립트 선택 버림(상태가 바뀜)"; }
            return;
        }
        if (IsHostUserCommandRunning())
        {
            ClearUnappliedCommit(run.St, c);
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (host command running before apply) area=move");
            return;
        }
        if (!DestApproachOn && Goal.kind == GoalKind.Goto)
        {
            var gotoVerdict = AIPlaceGoal.EvaluateGotoTarget(server, player);
            if (gotoVerdict.Status != GoalTargetStatus.Valid)
            {
                if (d != null && d.Replan) run.St?.CancelPendingReplan();
                ClearUnappliedCommit(run.St, c);
                AIGoals.CheckSoon();
                AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (goto target {gotoVerdict.Status} before apply) area=move");
                return;
            }
        }
        if (TryGetActiveDestApproach(out var approachState))
        {
            if (!string.Equals(run.ApproachTargetKey, approachState.TargetKey ?? "", StringComparison.Ordinal))
            {
                ClearUnappliedCommit(run.St, c);
                AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT dropped (dest approach target changed '{run.ApproachTargetKey}' -> '{approachState.TargetKey}') area=move");
                _needCall = true;
                _needReason = "목적지 접근 대상 변경";
                return;
            }
            if (d.Tier != "warp" && (d.Replan || run.ApproachNoCloser))
            {
                if (IsDestApproachReplanPending())
                {
                    ClearUnappliedCommit(run.St, c);
                    AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT deferred (dest approach replan pending for '{approachState.TargetKey}') area=move");
                    _needCall = true;
                    _needReason = "목적지 접근 재계획 대기 중 소진 보류";
                    return;
                }
                var blockedList = AIStallText.SplitTargets(_blockNote);
                string blocked = AIStallText.Targets(blockedList);
                DestApproachCause cause = d.Replan ? d.WorkCause : DestApproachCause.NoCloser;
                string areaId = approachState.AreaId ?? "";
                string prefix = approachState.Prefix ?? "";
                string targetLabel = approachState.TargetLabel ?? "";
                string targetKey = approachState.TargetKey ?? "";
                string stationId = approachState.StationId ?? "";
                int ax = approachState.X;
                int ay = approachState.Y;
                string blockWhy = cause == DestApproachCause.NoCloser
                    ? AIDestApproachRules.FormatNoCloserReason(prefix, targetLabel, ax, ay, AIDestApproachRules.DefaultNoCloserSeconds, run.ApproachBestDist, run.ApproachDistNow, blocked)
                    : AIDestApproachRules.FormatBlockReason(prefix, d.ReplanReason, targetLabel, ax, ay, blocked);
                string causeLower = cause.ToString().ToLowerInvariant();
                AIPlayerSpikeMod.Log($"DEST-APPROACH-BLOCKED (decision #{run.Id}): area={areaId} cause={causeLower} elapsed={run.ApproachElapsed:F1}s best={run.ApproachBestDist:F1} target={targetKey}: {blockWhy} area=move");
                ToolShortSealInfo chestSeal = default;
                if (cause == DestApproachCause.Nothing && d.Replan && d.NoPathJudged
                    && targetKey.StartsWith("chest:", StringComparison.Ordinal)
                    && !AIBase.InWorldBase(new int2(ax, ay)))
                {
                    var chestMem = AIChestStock.MemAt(ax, ay);
                    if (chestMem != null)
                    {
                        var chestStands = AIInventory.ChestStands(server, player, chestMem, out _);
                        if (chestStands.Count > 0)
                            chestSeal = AITunnel.CheckToolShortSeal(server, player, chestStands);
                    }
                }
                var block = new DestApproachBlock
                {
                    AreaId = areaId,
                    Cause = cause,
                    Why = blockWhy,
                    WorkWay = d.Replan ? d.WorkWay : default,
                    NoPathJudged = d.Replan && d.NoPathJudged,
                    X = ax,
                    Y = ay,
                    TargetKey = targetKey,
                    TargetLabel = targetLabel,
                    StationId = stationId,
                    ElapsedSeconds = run.ApproachElapsed,
                    BestDist = run.ApproachBestDist,
                    ToolShortConfirmed = chestSeal.Confirmed,
                    ToolShortNeedDamage = chestSeal.NeedDamage,
                    TestedDamage = chestSeal.TestedDamage,
                    BlockTiles = chestSeal.BlockTiles,
                };
                if (d.MoveTacticReplan) MarkDangerWaitReported(AIMoveTacticClient.ActiveFledSpotIdForCurrent(now));
                AIDestApproachRules.MarkExhausted(approachState);
                AIMoveTacticClient.AbortForCurrent();
                DispatchDestApproachBlocked(server, player, now, block);
                return;
            }
        }
        if (!d.Replan && (d.Tier == "warp" || c != null && c.kind != "wait")) AIGoals.ClearBoatBlock?.Invoke();
        if (d.Tier != "warp") AIWarpRuntime.ReleaseCompletedApproach();
        if (d.Tier == "warp")
        {
            if (Goal.kind == GoalKind.Follow) { run.DecidedFollowRev = run.GoalRev; run.FollowBlocked = false; }
            AIWarpRuntime.Apply(server, player, now, row, run.St);
            return;
        }
        if (!DestApproachOn && Goal.kind == GoalKind.Follow)
        {
            run.DecidedFollowRev = run.GoalRev;
            run.FollowBlocked = d.Nothing;
        }
        run.PeerGraveWaiting = d.PeerGraveWait;
        if (!DestApproachOn && Goal.kind == GoalKind.Explore)
        {
            if (d.Nothing && !d.MoveTacticReplan) { if (!d.FarZoneShut && !AIFarExplore.Relooking) RecordExploreNoTarget(server, player); }   // (shut by the danger zones it opens again, and a map that changed is looked at first: nothing is recorded)
            else if (c != null && c.kind != "wait") run.ExploreNoTarget = false;
        }
        if (d.Replan)
        {
            var blockedList = AIStallText.SplitTargets(_blockNote);
            run.UpperCalls++;
            var ev = AIGoals.BoatBlockEvent?.Invoke(server, player, d.ReplanReason) ?? EventRecord.ReplanMoveScriptStall(d.ReplanReason, blockedList);
            AIPlayerSpikeMod.Log($"SCRIPT-REPLAN #{run.UpperCalls} (decision #{run.Id}): {AIReportEvents.RenderEvent(ev, 0, 0)} area=move");
            try
            {
                AIPlanner.RequestReplan(server, player, ev);
                if (d.MoveTacticReplan)
                {
                    int spotId = AIMoveTacticClient.ActiveFledSpotIdForCurrent(now);
                    if (spotId >= 0) MarkDangerWaitReported(spotId);
                    if (d.MoveTacticFuseReplan) AIMoveTacticClient.NoteFuseReplanSent(AIGoals.GoalRevision);
                    AIMoveTacticClient.CancelActiveBlock("replan_upper 상위 인계 완료");
                }
                if (d.SaySpotId >= 0) MarkDangerWaitReported(d.SaySpotId);
                if (run.St != null)
                {
                    run.St.MarkFollowReported(d.FollowReportKey);
                }
                if (d.HostAfkNotify && d.HostAfkStillSince >= 0f)
                    run.NotifiedHostStillSince = d.HostAfkStillSince;
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: re-plan request failed", e); }
        }
        // 커밋 5 바꿈 2: the one bag sort after the grave (no choice of the build: the rules start it here)
        if (d.StartMoveHoe) { StartMoveHoe(server, player, run, now, d.MoveHoeDest); return; }
        if (d.Tidy)
        {
            run.IdleSince = -1f;
            AIPlayerSpikeMod.Log($"DECISION #{run.Id} SCRIPT RESULT rule={d.Rule} (bag sort after the grave) area=move");
            try { AIBody.StartSkill(server, player, new BagTidySkill(AIGoals.GoalRevision), now); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("move rules: bag sort start failed", e); run.TidyDoneRev = AIGoals.GoalRevision; AIGoals.CheckSoon(); }
            return;
        }
        if (!string.IsNullOrEmpty(d.DetourDryFailedWhy))
        {
            AIMoveTacticClient.NoteBlockFailed(d.DetourDryFailedWhy, now);
            if (c != null && c.kind == "stop_action")
                run.ApplyPick(server, player, now, c, row, d.Rule);
            MoveScriptWake("마른 우회 실패 재판단");
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if (d.Rule == "M-이동경계판정중" && !AIMoveTacticClient.HasPendingForCurrent())
        {
            float wakeAt = AIMoveTacticClient.NextAllowedAtForCurrent();
            float delay = wakeAt > now ? Math.Min(MoveTacticBook.MinCallGapSeconds, Math.Max(0.1f, wakeAt - now)) : 0.1f;
            if (c != null && c.kind == "stop_action")
                run.ApplyPick(server, player, now, c, row, d.Rule);
            _retryAt = now + delay; _needCall = true; _needReason = "이동 경계 판정 최소 간격 대기 재살핌";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if ((d.FarWaiting || d.DestFarWaiting) && (c == null || c.kind == "wait"))
        {
            _retryAt = now + 0.25f; _needCall = true; _needReason = d.DestFarWaiting ? "이동탐험 스크립트: 먼 목적지 전역 경로를 찾는 동안 다시 살핌" : "이동탐험 스크립트: 먼 새 땅을 찾거나 방향을 묻는 동안 다시 살핌";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if (c == null)
        {
            if (MoveRunState.IsDangerWaitRule(d.Rule)) StopSkillForDangerWait(server, player, now);
            if (run.PendingContDetourSwitch && MoveRunState.IsDangerWaitRule(d.Rule))
            {
                _retryAt = 0f; _lastCallStart = -999f; _needCall = true; _needReason = "이동탐험 스크립트: 위험 구역 우회 경로 즉시 전환";
                if (run.IdleSince < 0f) run.IdleSince = now;
                return;
            }
            // nothing to pick and nothing running: stand until the next look (the wait setting), then look again
            _retryAt = now + Settings().waitSeconds; _needCall = true; _needReason = "이동탐험 스크립트: 고를 것이 없어 다시 살핌";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if (run.PendingContDetourSwitch && MoveRunState.IsDangerWaitRule(d.Rule) && c.kind == "wait")
        {
            StopSkillForDangerWait(server, player, now);
            _retryAt = 0f; _lastCallStart = -999f; _needCall = true; _needReason = "이동탐험 스크립트: 위험 구역 우회 경로 즉시 전환";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if (d.Rule == "M-채굴후보대기" && c != null && c.kind == "wait")
        {
            // Short re-check while waiting for frontier search; FrontierJobDone wakes earlier when ready.
            _retryAt = now + 0.25f; _needCall = true; _needReason = "채굴 모드: 벽 덩어리 탐색 결과 대기 재살핌";
            if (run.IdleSince < 0f) run.IdleSince = now;
            return;
        }
        if (d.DetourDrySucceeded)
            AIMoveTacticClient.CancelActiveBlock("마른 경로 개통으로 우회 완료");
        if (c.kind == "farwalk") AIFarExplore.Leaving(d.FarExits);
        if (d.DetourDryDirectStarted && MoveRunState.IsDestFarKey(c.key))
            AIMoveTacticClient.NoteDetourDryDirectWalkPending(c.key);
        run.ApplyPick(server, player, now, c, row, d.Rule);
        if (d.DetourDryDirectStarted)
        {
            if (AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running && MoveRunState.IsDestFarKey(AIBody.Current.Key))
                AIMoveTacticClient.ExtendDetourDryForDirectWalk();
            else if (_held != c)
                AIMoveTacticClient.ClearDetourDryDirectWalkPending(c.key);
        }
    }

    internal static bool TryCachedPlan(World server, Entity player, int2 target, out TunnelPlan plan)
    {
        plan = null;
        if (server == null || !server.IsCreated) return false;
        long k = ((long)target.x << 32) ^ (uint)target.y;
        var plans = _building != null ? _building.Plans : S._plans;
        if (!plans.TryGetValue(k, out var c)) return false;
        if (_building != null) { plan = c.plan; return true; }
        float now = Time.realtimeSinceStartup;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        if (c.mapRev != AITravel.MapRev) return false;
        if (c.plan == null && now - c.at < 10f && math.cmax(math.abs(c.from - me)) <= math.max(6, (int)(math.distance((float2)me, (float2)target) / 8f))) return true;
        if (c.plan != null && now - c.at < (_inCombat ? 2f : 5f) && math.cmax(math.abs(c.from - me)) <= math.max(2, c.plan.path.Count / 10)) { plan = c.plan; return true; }
        return false;
    }
}

// 이동탐험 커밋 5 (사용자 결정 2026-11-14 바꿈 2): after a grave's recovery the bag is sorted once (the game's sort, the bag tree's
// own sort_bag move: AIInventoryBulk) and what the sort took out of the hotbar is put back. The hotbar's items (weapon, pick,
// food … held and used) are read first; the sort skips the hotbar 0~9 in its order, but merging may move a hotbar stack into a
// bag stack — those go back by the bag menu's own carried moves (AIInventory.MenuMoves "move": into an empty slot / onto the
// same stack, or the whole slots exchanged). The plan is MoveTidyRules.Restore (Core). Nothing to sort (fewer than 2 items
// outside the hotbar: the existing condition): done at once without a request.
public sealed class BagTidySkill : AISkill
{
    private readonly List<BagSlot> _before = new List<BagSlot>();
    private int _hotFrom, _hotTo, _i, _back; private bool _sorted, _runningMarked;
    private List<TidyMove> _plan; private InventorySkill _sub; private string _nothing = "", _sortEnd = "";
    private readonly List<string> _skipped = new List<string>();
    private readonly bool? _knownFull;
    public bool IsAuto { get; }
    public bool EnteredStart { get; private set; }
    public override bool SuppressFailureReport => IsAuto;
    public BagTidySkill(int goalRev) { Name = "무덤 뒤 가방 정렬"; string rawKey = MoveRunState.TidyKeyHead + goalRev; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, MoveRunState.TidyKeyHead + "#")); }
    private BagTidySkill(string name, string key, bool isAuto, bool? knownFull = null) { Name = name; SetWorkKey(key, FailureWorkKeyFact.Plain(key)); IsAuto = isAuto; _knownFull = knownFull; }
    public static BagTidySkill Auto(bool? knownFull = null) => new BagTidySkill("자동 가방 정렬", "auto_bag_tidy", true, knownFull);

    private static List<BagSlot> ReadSlots(World w, Entity p, IEnumerable<int> slots)
    {
        var l = new List<BagSlot>();
        foreach (int i in slots) if (AIInventory.Read(w, p, i, out var x)) l.Add(new BagSlot(i, (int)x.objectID, x.variation, AIInventory.Quantity(x)));
        return l;
    }

    private void RecordFailure(string normKey, string shape, string reason, IReadOnlyList<string> targets, float now)
    {
        if (!IsAuto) AIPlanner.RecordFailure(Name, normKey, shape, reason, targets, AIBrain.Goal != null && AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now);
    }

    public override bool Start(World server, Entity player, float now)
    {
        AIHotbarPinGame.RestoreAllBorrows(server, player, "before-bag-tidy");
        EnteredStart = true;
        _runningMarked = true;
        AIBrain.NoteBagTidyStart(server, player, _knownFull);
        try
        {
            _hotFrom = AIInventory.MainStart(server, player); _hotTo = Math.Min(10, AIInventory.MainEnd(server, player));
            var hot = new List<int>(); for (int i = _hotFrom; i < _hotTo; i++) hot.Add(i);
            _before.AddRange(ReadSlots(server, player, hot));
            Facts.Add("hotbar before: " + string.Join(" ", _before.FindAll(b => b.Id != 0).ConvertAll(b => $"{b.Slot}:{(ObjectID)b.Id}x{b.Amount}")));
            var sort = AIInventoryBulk.Moves(server, player, "bag", Entity.Null, sortOnly: true).Find(m => m.mode == "sort_bag");
            if (sort == null) { _nothing = AIInventoryBulk.Stale(server, player, new AIInventoryMove { mode = "sort_bag", fromEntity = player, toEntity = player }) ?? "정렬 선택지 없음"; return true; }
            sort.goal = null;
            _sub = new InventorySkill(sort, autoBagSort: IsAuto);
            if (!_sub.Start(server, player, now))
            {
                var wk = _sub.ResolveWorkKey(); var rf = _sub.ResolveFailure();
                RecordFailure(wk.NormalizedKey, rf.Shape, rf.Text, _sub.ResolveTargets(), now);
                _nothing = _sub.Reason; _sub = null;
            }
            return true;
        }
        catch
        {
            _runningMarked = false;
            AIBrain.NoteBagTidyEnd();
            throw;
        }
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (!_sorted)
        {
            if (_sub == null)
            {
                AIHotbarPinGame.TryEnsurePins(server, player, "bag-tidy-done");
                return Finish(SkillStatus.Done, "가방 정렬 안 함: " + _nothing);
            }
            var input = _sub.Tick(server, player, now);
            if (_sub.Status == SkillStatus.Running) return input;
            if (_sub.Status == SkillStatus.Failed)
            {
                var wk = _sub.ResolveWorkKey(); var rf = _sub.ResolveFailure();
                RecordFailure(wk.NormalizedKey, rf.Shape, rf.Text, _sub.ResolveTargets(), now);
            }
            _sortEnd = $"{_sub.Status}: {_sub.Reason}"; Facts.AddRange(_sub.Facts); _sub.Cleanup(server); _sub = null; _sorted = true;
            _plan = MoveTidyRules.Restore(_before, ReadSlots(server, player, AIInventory.CarriedSlots(server, player)), _hotFrom, _hotTo);
            AIPlayerSpikeMod.Log($"SKILL {Name}: sort {_sortEnd}; hotbar back {_plan.Count} [{string.Join(", ", _plan.ConvertAll(m => m.ToString()))}]");
        }
        if (_sub != null)
        {
            var input = _sub.Tick(server, player, now);
            if (_sub.Status == SkillStatus.Running) return input;
            var s = _sub; _sub = null; s.Cleanup(server);
            if (s.Status == SkillStatus.Failed)
            {
                var m0 = _plan[_i - 1]; var wk = s.ResolveWorkKey(); var rf = s.ResolveFailure();
                RecordFailure(wk.NormalizedKey, $"{m0.Shape()} {rf.Shape}", $"{m0} {rf.Text}", s.ResolveTargets(), now);
            }
            if (s.Status == SkillStatus.Done) _back++; else _skipped.Add($"{_plan[_i - 1]} {s.Reason}");
            return BodyInput.Idle;
        }
        while (_i < _plan.Count)
        {
            var m = _plan[_i++];
            if (IsAuto && (AIBrain.GoalPinsSlot(AIBrain.Goal, m.From) || AIBrain.GoalPinsSlot(AIBrain.Goal, m.To)))
            {
                _skipped.Add($"{m} 지목 칸 보호로 건너뜀");
                continue;
            }
            var move = AIInventory.MenuMoves(server, player, player, m.From, "move", Entity.Null, Entity.Null, "", m.Swap ? 1 : m.Count).Find(x => x.to == m.To && x.swap == m.Swap);
            if (move == null)
            {
                string rawKey = $"bagtidy:{m}"; string mShape = m.Shape();
                RecordFailure($"bagtidy:{mShape}", $"{mShape} 옮기기 선택지 없음", $"{m} 옮기기 선택지 없음", new[] { AIFailureText.TrimKeyTarget(rawKey) }, now);
                _skipped.Add($"{m} 옮기기 선택지 없음"); continue;
            }
            move.goal = null;
            _sub = new InventorySkill(move, tidyRestore: true);
            if (!_sub.Start(server, player, now))
            {
                string rawKey = $"bagtidy:{m}"; string mShape = m.Shape(); var rf = _sub.ResolveFailure();
                string tgt = !string.IsNullOrEmpty(rf.ReasonTarget) ? rf.ReasonTarget : AIFailureText.TrimKeyTarget(rawKey);
                RecordFailure($"bagtidy:{mShape}", $"{mShape} {rf.Shape}", $"{m} {rf.Text}", new[] { tgt }, now);
                _skipped.Add($"{m} {_sub.Reason}"); _sub = null; continue;
            }
            return BodyInput.Idle;
        }
        AIHotbarPinGame.TryEnsurePins(server, player, "bag-tidy-done");
        return Finish(SkillStatus.Done, $"가방 정렬 {_sortEnd}; 핫바에서 빠진 {_plan.Count}칸 가운데 {_back}칸 되돌림{(_skipped.Count > 0 ? " (못 한 것: " + string.Join("; ", _skipped) + ")" : "")}");
    }

    public override void Cleanup(World server)
    {
        try
        {
            if (_sub != null) { var sub = _sub; _sub = null; sub.Cleanup(server); }
        }
        finally
        {
            if (_runningMarked) { _runningMarked = false; AIBrain.NoteBagTidyEnd(); }
        }
    }
}
