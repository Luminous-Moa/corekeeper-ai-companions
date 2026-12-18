// Host, teammate and enemy observations shared by follow and food choices.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBrain
{
    internal struct FollowHostState
    {
        public bool Known, Visible, Alive, Near, IsAi;
        public Entity Entity;
        public string Key, Label;
        public float X, Y, Dist;
    }

    // Resolves the current follow target (human host or named AI teammate) once per candidate build.
    internal static FollowHostState ResolveFollowTarget(World server, Entity player, List<SeenPlayer> mates, string where = null)
    {
        string targetWhere = where ?? "";
        if (mates != null)
        {
            SeenPlayer downMatch = null;
            foreach (var p in mates)
            {
                if (!AITeammates.MatchesSeenPlayer(targetWhere, p)) continue;
                if (p.maxHealth <= 0 || p.health > 0)
                {
                    return new FollowHostState
                    {
                        Known = true,
                        Visible = true,
                        Alive = true,
                        Near = AIRunGate.HostWatch(Goal.kind == GoalKind.Follow, true, p.dist),
                        IsAi = p.isAi,
                        Entity = p.entity,
                        Key = "follow:" + p.entity.Index,
                        Label = p.name ?? "",
                        X = p.pos.x,
                        Y = p.pos.z,
                        Dist = p.dist,
                    };
                }
                if (downMatch == null) downMatch = p;
            }
            if (downMatch != null)
            {
                return new FollowHostState
                {
                    Known = false,
                    Visible = true,
                    Alive = false,
                    Near = false,
                    IsAi = downMatch.isAi,
                    Entity = downMatch.entity,
                    Key = "follow:" + downMatch.entity.Index,
                    Label = downMatch.name ?? "",
                    X = downMatch.pos.x,
                    Y = downMatch.pos.z,
                    Dist = downMatch.dist,
                };
            }
        }
        if (!AITeammates.Target(server, player, targetWhere, out Entity te, out float3 tpos, out string tname, out bool isAi, out bool live, out float _))
            return new FollowHostState { Known = false, Visible = false, Alive = true, IsAi = !AITeammates.IsHostToken(targetWhere) };
        if (!isAi && live && te != Entity.Null)
            AITeammates.SampleHostStill(server, te, tpos, Time.realtimeSinceStartup);
        var em = server.EntityManager;
        if (te != Entity.Null && em.Exists(te) && em.HasComponent<HealthCD>(te) && em.GetComponentData<HealthCD>(te).health <= 0)
        {
            return new FollowHostState
            {
                Known = false,
                Visible = false,
                Alive = false,
                Near = false,
                IsAi = isAi,
                Entity = te,
                Key = "follow:" + te.Index,
                Label = tname ?? "",
                X = tpos.x,
                Y = tpos.z,
            };
        }
        var mePos = AIBody.Pos(server, player);
        return new FollowHostState
        {
            Known = true,
            Visible = false,
            Alive = true,
            Near = false,
            IsAi = isAi,
            Entity = te,
            Key = "follow:" + te.Index,
            Label = tname ?? "",
            X = tpos.x,
            Y = tpos.z,
            Dist = math.distance(mePos.xz, tpos.xz),
        };
    }

    private sealed partial class CandBuild
    {
        public IEnumerable<int> EnemiesSteps()
        {
            // other players on this character's own screen (host, other AI characters)
            mates = AITeammates.Visible(server, player, o.enemies);
            _followHost = Goal.kind == GoalKind.Follow ? ResolveFollowTarget(server, player, mates, Goal.where) : default;
            if (_buildingJob != null) _buildingJob.FollowHost = _followHost;
            // a running retreat: the open plan to its point is asked first in the build (the retreat option reads the same plan)
            if (cur is RetreatSkill rsAhead)
            {
                foreach (var step in AheadOpen(rsAhead.Point)) yield return step;
                OpenPlanC(server, player, rsAhead.Point, out _);
            }
        }

        public IEnumerable<int> FollowSteps()
        {
            S._pathBlockers.Clear(); S._pathBlockerGoal = "";
            // follow: the resolved follow target (host or AI teammate) or visible teammates (explore goal). One stable key per
            // player ("follow:<entity>"; the walk re-aims as they move, so choosing it again continues it).
            foreach (var p in mates)
            {
                if (p.maxHealth > 0 && p.health <= 0) continue;
                if (p.dist <= 3f) continue;
                string k = "follow:" + p.entity.Index;
                if (k == curKey) continue;
                bool isTarget = Goal.kind == GoalKind.Follow && _followHost.Known && p.entity == _followHost.Entity;
                // Records walls along a failed follow route so mine/break/root choices mark them as path blockers.
                if (isTarget && AIWayLayer.Choices.WayLost(k))
                {
                    int2 ht = AIBody.TileOf(p.pos);
                    foreach (var step in PreparePlan(server, player, ht)) yield return step;
                    var bp = PlanC(server, player, ht, out _);
                    if (bp != null) foreach (var w in bp.walls) if (!S._pathBlockers.Contains((w.p.x, w.p.y))) S._pathBlockers.Add((w.p.x, w.p.y));
                    S._pathBlockerGoal = "따라가기";
                    AIPlayerSpikeMod.Log($"BRAIN: follow way to ({ht.x},{ht.y}) failed; blocked cells on the dig route: {(bp == null ? "no route" : bp.walls.Count.ToString())}");
                }
                lFollow.Add(new AICandidate { kind = "follow", key = k, entity = p.entity, tile = AIBody.TileOf(p.pos), targetLabel = p.name, progress = isTarget,
                    offScreen = isTarget });
            }
            // Off-screen follow target (host or named AI teammate) — walks toward live position (or last seen) with the same blocker facts.
            if (Goal.kind == GoalKind.Follow && _followHost.Known && !_followHost.Visible
                && AITeammates.Target(server, player, Goal.where, out Entity te, out float3 tp, out string tn, out bool _, out bool live, out float seenAt))
            {
                string k = "follow:" + te.Index;
                float hd = math.distance(o.pos.xz, tp.xz);
                int2 ht = AIBody.TileOf(tp);
                if (k != curKey && hd > 3f)
                {
                    if (AIWayLayer.Choices.WayLost(k))
                    {
                        foreach (var step in PreparePlan(server, player, ht)) yield return step;
                        var bp = PlanC(server, player, ht, out _);
                        if (bp != null) foreach (var w in bp.walls) if (!S._pathBlockers.Contains((w.p.x, w.p.y))) S._pathBlockers.Add((w.p.x, w.p.y));
                        S._pathBlockerGoal = "따라가기";
                        AIPlayerSpikeMod.Log($"BRAIN: follow way to the off-screen target ({ht.x},{ht.y}) failed; blocked cells on the dig route: {(bp == null ? "no route" : bp.walls.Count.ToString())}");
                    }
                    lFollow.Add(new AICandidate { kind = "follow", key = k, entity = te, tile = ht, targetLabel = tn, progress = true, offScreen = true, lastKnown = live ? (float3?)null : tp });
                }
            }
            yield return 0;
        }
    }
}
