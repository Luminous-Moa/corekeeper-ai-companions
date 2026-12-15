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
        public bool Known, Visible, Alive, Near;
        public Entity Entity;
        public string Key, Label;
        public float X, Y, Dist;
    }

    // Resolves the current human host once per candidate build from visible teammates or off-screen host lookup.
    internal static FollowHostState ResolveFollowHost(World server, Entity player, List<SeenPlayer> mates)
    {
        if (mates != null)
        {
            SeenPlayer downHuman = null;
            foreach (var p in mates)
            {
                if (p.isAi) continue;
                if (p.maxHealth <= 0 || p.health > 0)
                {
                    return new FollowHostState
                    {
                        Known = true,
                        Visible = true,
                        Alive = true,
                        Near = AIRunGate.HostWatch(Goal.kind == GoalKind.Follow, true, p.dist),
                        Entity = p.entity,
                        Key = "follow:" + p.entity.Index,
                        Label = p.name ?? "",
                        X = p.pos.x,
                        Y = p.pos.z,
                        Dist = p.dist,
                    };
                }
                if (downHuman == null) downHuman = p;
            }
            if (downHuman != null)
            {
                return new FollowHostState
                {
                    Known = false,
                    Visible = true,
                    Alive = false,
                    Near = false,
                    Entity = downHuman.entity,
                    Key = "follow:" + downHuman.entity.Index,
                    Label = downHuman.name ?? "",
                    X = downHuman.pos.x,
                    Y = downHuman.pos.z,
                    Dist = downHuman.dist,
                };
            }
        }
        if (!AITeammates.Host(server, player, out Entity he, out float3 hpos, out string hname, out bool _, out float _))
            return new FollowHostState { Known = false, Visible = false, Alive = true };
        var em = server.EntityManager;
        if (he != Entity.Null && em.Exists(he) && em.HasComponent<HealthCD>(he) && em.GetComponentData<HealthCD>(he).health <= 0)
        {
            return new FollowHostState
            {
                Known = false,
                Visible = false,
                Alive = false,
                Near = false,
                Entity = he,
                Key = "follow:" + he.Index,
                Label = hname ?? "",
                X = hpos.x,
                Y = hpos.z,
            };
        }
        var mePos = AIBody.Pos(server, player);
        return new FollowHostState
        {
            Known = true,
            Visible = false,
            Alive = true,
            Near = false,
            Entity = he,
            Key = "follow:" + he.Index,
            Label = hname ?? "",
            X = hpos.x,
            Y = hpos.z,
            Dist = math.distance(mePos.xz, hpos.xz),
        };
    }

    private sealed partial class CandBuild
    {
        public IEnumerable<int> EnemiesSteps()
        {
            // other players on this character's own screen (host, other AI characters)
            mates = AITeammates.Visible(server, player, o.enemies);
            _followHost = Goal.kind == GoalKind.Follow ? ResolveFollowHost(server, player, mates) : default;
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
            // follow: the host (follow goal) or a teammate on screen (explore goal: exploring together). One stable key per
            // player ("follow:<entity>"; the walk re-aims as they move, so choosing it again continues it).
            foreach (var p in mates)
            {
                if (p.maxHealth > 0 && p.health <= 0) continue;
                if (p.dist <= 3f) continue;
                string k = "follow:" + p.entity.Index;
                if (k == curKey) continue;
                // Records walls along a failed host-follow route so mine/break/root choices mark them as path blockers.
                if (Goal.kind == GoalKind.Follow && !p.isAi && AIWayLayer.Choices.WayLost(k))
                {
                    int2 ht = AIBody.TileOf(p.pos);
                    foreach (var step in PreparePlan(server, player, ht)) yield return step;
                    var bp = PlanC(server, player, ht, out _);
                    if (bp != null) foreach (var w in bp.walls) if (!S._pathBlockers.Contains((w.p.x, w.p.y))) S._pathBlockers.Add((w.p.x, w.p.y));
                    S._pathBlockerGoal = "따라가기";
                    AIPlayerSpikeMod.Log($"BRAIN: follow way to ({ht.x},{ht.y}) failed; blocked cells on the dig route: {(bp == null ? "no route" : bp.walls.Count.ToString())}");
                }
                lFollow.Add(new AICandidate { kind = "follow", key = k, entity = p.entity, tile = AIBody.TileOf(p.pos), targetLabel = p.name, progress = Goal.kind == GoalKind.Follow && !p.isAi,
                    offScreen = Goal.kind == GoalKind.Follow && !p.isAi });   // N2: the follow goal's walk to the host goes on when the host leaves the screen
            }
            // N2 (재실기 2026-11-09): the follow goal's host off this AI's screen — the way toward the position the game holds
            // (else the last seen one, said so), walked by the same follow (AIFollowFar); the same D16 blocked-cell facts
            if (Goal.kind == GoalKind.Follow && !mates.Exists(p => !p.isAi) && AITeammates.Host(server, player, out Entity he, out float3 hp, out string hn, out bool live, out float seenAt))
            {
                string k = "follow:" + he.Index;
                float hd = math.distance(o.pos.xz, hp.xz);
                int2 ht = AIBody.TileOf(hp);
                if (k != curKey && hd > 3f)
                {
                    if (AIWayLayer.Choices.WayLost(k))
                    {
                        foreach (var step in PreparePlan(server, player, ht)) yield return step;
                        var bp = PlanC(server, player, ht, out _);
                        if (bp != null) foreach (var w in bp.walls) if (!S._pathBlockers.Contains((w.p.x, w.p.y))) S._pathBlockers.Add((w.p.x, w.p.y));
                        S._pathBlockerGoal = "따라가기";
                        AIPlayerSpikeMod.Log($"BRAIN: follow way to the off-screen host ({ht.x},{ht.y}) failed; blocked cells on the dig route: {(bp == null ? "no route" : bp.walls.Count.ToString())}");
                    }
                    lFollow.Add(new AICandidate { kind = "follow", key = k, entity = he, tile = ht, targetLabel = hn, progress = true, offScreen = true, lastKnown = live ? (float3?)null : hp });
                }
            }
            yield return 0;
        }
    }
}
