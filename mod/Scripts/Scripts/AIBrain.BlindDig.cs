using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBrain
{
    internal static bool IsDigExploreMode => !DestApproachOn && Goal.IsReal && Goal.kind == GoalKind.Explore && Goal.mode == "dig";

    private static MoveRunParams BlindParams(bool fromWatch, bool digMode)
        => MoveBlindRules.EffectiveParams(MoveRunParams.For(AIAgent.Cur.Id), fromWatch, digMode);

    private static MoveRunParams BlindParams(bool fromWatch)
        => BlindParams(fromWatch, IsDigExploreMode);

    internal static int BlindMaxFills(bool fromWatch) => Math.Max(0, BlindParams(fromWatch).DigBlindMaxFills);

    internal static bool BlindFenceFallbackWanted => MoveRunState.IsDest(Goal.kind) || (DestApproachOn && !DestApproachWalkOnly) || Goal.kind == GoalKind.Follow;

    internal static bool ExploreBlindWanted(List<AICandidate> lCraft, bool judgedNow, World server = null, Entity player = default)
    {
        var p = MoveRunParams.For(AIAgent.Cur.Id);
        if (p.DigBlindMaxWalls <= 0 && p.DigBlindMaxFills <= 0) return false;
        if (MoveScriptInCharge && (Goal.kind == GoalKind.Explore || (MoveRunState.IsDest(Goal.kind) || (DestApproachOn && !DestApproachWalkOnly)) && MoveScriptDestDigs(lCraft, server, player) || Goal.kind == GoalKind.Follow && judgedNow)) return true;
        if (GatherScriptInCharge && judgedNow) return true;
        return false;
    }

    internal static MoveBlindRules.Queue MoveScriptBlindQueue(World server, Entity player, List<(int x, int y, int novelty, int cost)> ends, int2 me, List<(int x, int y, int r)> avoid,
        IList<(int x, int y, float until, int r, MoveBlindRules.BlindRejectKind kind)> blindAvoid, bool fromWatch, ref MoveBlindRules.BlindRejectCounts rejects, int fillAvail = 0, bool digMode = false, FollowHostState followHost = default,
        float2? mePos = null, float now = -1f, bool allowFenceFallback = false)
    {
        bool hasDest = false; bool useFence = false; int2 dest = default; var P = BlindParams(fromWatch, digMode);
        bool destOrFollow = MoveRunState.IsDest(Goal.kind) || DestApproachOn || Goal.kind == GoalKind.Follow;
        float posX = mePos.HasValue ? mePos.Value.x : me.x;
        float posY = mePos.HasValue ? mePos.Value.y : me.y;
        float tnow = now >= 0f ? now : UnityEngine.Time.realtimeSinceStartup;
        var avoidZones = AIPlanner.AvoidZonesNow();
        List<(float x, float y, float r)> blindAvoidZones = null;
        if (avoidZones != null && avoidZones.Count > 0)
        {
            int margin = destOrFollow ? 0 : AIAvoidRules.GeneralMarginTiles;
            blindAvoidZones = new List<(float x, float y, float r)>(avoidZones.Count);
            for (int i = 0; i < avoidZones.Count; i++)
            {
                var az = avoidZones[i];
                blindAvoidZones.Add((az.X, az.Y, az.R + margin));
            }
        }
        if (MoveRunState.IsDest(Goal.kind) || (DestApproachOn && !DestApproachWalkOnly))
        {
            hasDest = MoveDest(server, player, out dest, out _);
            useFence = hasDest;
        }
        else if (Goal.kind == GoalKind.Follow && followHost.Known && !followHost.Near)
        {
            hasDest = true;
            useFence = true;
            dest = new int2((int)math.round(followHost.X), (int)math.round(followHost.Y));
        }
        var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, Goal.kind, DestApproachOn,
            followHost.Known, followHost.Key, followHost.X, followHost.Y);
        bool followFled = !DestApproachOn && Goal.kind == GoalKind.Follow && policy.avoidFled;
        bool? gateNow = followFled && AIWayLayer.Memory.HasFledSpots ? AIWayLayer.Memory.LiveFledGate(server, player) : (bool?)null;
        var fledZones = !policy.avoidFled ? null : AIWayLayer.Memory.ActiveFledZones(tnow, posX, posY, destOrFollow && !followFled,
            policy.hasAllyPos || hasDest, policy.hasAllyPos ? policy.allyX : dest.x, policy.hasAllyPos ? policy.allyY : dest.y,
            AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(tnow), exemptNearDest: policy.exemptNearDest, gateNow: gateNow);
        float fence = -1f;
        if (useFence)
        {
            float bodyLine = math.distance((float2)me, (float2)dest);
            fence = _msRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && run.St != null && run.GoalRev == AIGoals.GoalRevision
                ? run.St.BuildFence(dest.x, dest.y, bodyLine, P, isFollow: Goal.kind == GoalKind.Follow) : MoveBlindRules.FenceLine(bodyLine, bodyLine, P);
        }
        for (int i = 0; i < ends.Count; i++)
        {
            if (!MoveBlindRules.Reachable(me.x, me.y, ends[i].x, ends[i].y, P, fillAvail))
            {
                if (!allowFenceFallback) rejects.OutOfRange++;
                continue;
            }
            if (!allowFenceFallback && !MoveBlindRules.InFence(ends[i].x, ends[i].y, hasDest, dest.x, dest.y, fence)) continue;
            if (allowFenceFallback && MoveBlindRules.InFence(ends[i].x, ends[i].y, hasDest, dest.x, dest.y, fence)) continue;
            if (MoveBlindRules.Covered(ends[i].x, ends[i].y, avoid))
            {
                if (MoveBlindRules.TryAvoidRejectKind(ends[i].x, ends[i].y, blindAvoid, out var ak))
                    rejects.Add(ak);
                continue;
            }
            if (MoveBlindRules.FledCovered(ends[i].x, ends[i].y, fledZones)
                || MoveBlindRules.AvoidZoneBlocked(posX, posY, ends[i].x, ends[i].y, blindAvoidZones))
                rejects.FledZone++;
        }
        return MoveBlindRules.BuildQueue(ends, me.x, me.y, P, avoid, hasDest, dest.x, dest.y, fence, fillAvail, fledZones, blindAvoidZones, posX, posY, fenceFallback: allowFenceFallback);
    }

    internal static string MoveScriptBlindNo(TunnelPlan plan, bool fromWatch, bool allowEdge, out bool heap, out MoveBlindRules.BlindRejectKind rejectKind, bool isWallEnd = false, bool digMode = false)
    {
        heap = false;
        rejectKind = MoveBlindRules.BlindRejectKind.None;
        bool pureWall = isWallEnd && plan.fills.Count == 0;
        var P = BlindParams(fromWatch, digMode);
        string no = MoveBlindRules.WayNo(plan.walls.Count, plan.fills.Count, plan.path.Count, P, pureWallEnd: pureWall);
        if (no != null)
        {
            rejectKind = !(P.DigBlindUnlimitedWalls && pureWall) && plan.walls.Count > Math.Max(0, P.DigBlindMaxWalls) ? MoveBlindRules.BlindRejectKind.WallLimit
                : plan.fills.Count > Math.Max(0, P.DigBlindMaxFills) ? MoveBlindRules.BlindRejectKind.FillLimit
                : MoveBlindRules.BlindRejectKind.WalkLimit;
            return no;
        }
        heap = true;
        if (!allowEdge)
            foreach (var w in plan.walls)
            {
                if (AIEdge.AnyPlanActive && AIEdge.OpensEdge(w.p))
                {
                    rejectKind = MoveBlindRules.BlindRejectKind.BaseEdge;
                    return $"기지 가장자리 벽 ({w.p.x},{w.p.y})를 지남";
                }
            }
        return null;
    }

    // Plans a blind dig under the active trapped or normal safety policy with fill cap.
    internal static TunnelPlan MoveScriptBlindPlan(World server, Entity player, int2 t, bool trapped, Func<int2, ObjectID, bool> placedCloser, out string why, int maxFills = -1)
        => trapped
            ? PlanC(server, player, t, out why, noExplosive: true, allowEdge: true, maxFills: maxFills)
            : PlanC(server, player, t, out why, noExplosive: true, allowEdge: false, closeWall: placedCloser, strictEdge: true, maxFills: maxFills);

    internal static void MoveScriptBlindMark(AICandidate c) { c.digBlind = true; c.digAvoidExplosive = true; c.digEdgeOk = new List<int2>(); }
}
