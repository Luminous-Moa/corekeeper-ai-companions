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
        public bool Known, Visible, Alive, Near, IsAi, NeedsBoatDisembark;
        public Entity Entity;
        public string Key, Label;
        public float X, Y, Dist;
        public bool HostHuntBoss, HostHuntMobile, HostHuntWaiting, HostHuntAssistAllowed, HostHuntSafeStand;
        public string HostHuntStandKey;
        public string DestWhy;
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
                    bool needsLand = FollowSkill.NeedsLandDisembark(server, player, p.pos);
                    return new FollowHostState
                    {
                        Known = true,
                        Visible = true,
                        Alive = true,
                        Near = !needsLand && AIRunGate.HostWatch(Goal.kind == GoalKind.Follow, true, p.dist),
                        NeedsBoatDisembark = needsLand,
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
            NeedsBoatDisembark = FollowSkill.NeedsLandDisembark(server, player, tpos),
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
            if (Goal.kind == GoalKind.Follow) AIWayLayer.Memory.RememberFollowHost(_followHost);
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
            if (Goal.kind == GoalKind.Follow && _followHost.Known && _followHost.IsAi
                && AICombatBossRead.TryReadFollowedAllyHunt(server, out _, out var leaderHunt))
            {
                _followHost.HostHuntBoss = true;
                _followHost.HostHuntMobile = leaderHunt.IsMobileBoss;
                bool gaveUp = false;
                if (leaderHunt.BossId != ObjectID.None)
                {
                    int2 attemptTile = leaderHunt.IsMobileBoss
                        ? int2.zero
                        : (leaderHunt.HasArenaTile ? leaderHunt.ArenaTile : leaderHunt.Target);
                    gaveUp = AICombatBossRead.IsAttemptGaveUp(leaderHunt.BossId, attemptTile, Time.realtimeSinceStartup, out _);
                }
                _followHost.HostHuntAssistAllowed = leaderHunt.BossId == ObjectID.None || (leaderHunt.Supported && !gaveUp);
                bool hasTarget = leaderHunt.HasTarget;
                float tx = hasTarget ? leaderHunt.Target.x : _followHost.X;
                float ty = hasTarget ? leaderHunt.Target.y : _followHost.Y;
                bool standActive = _followHost.HostHuntMobile
                    && AICombatBoss.ShouldUseCompanionMobileHuntStand(leaderHunt.WaitingAmbushOrIntercept, hasTarget, _followHost.X, _followHost.Y, tx, ty);
                _followHost.HostHuntWaiting = standActive;

                bool needNoAssistEscape = false;
                bool needMobileStand = false;
                bool noAssistUseLocal = false;
                float noAssistAnchorX = _followHost.X, noAssistAnchorY = _followHost.Y;
                if (!_followHost.HostHuntAssistAllowed)
                {
                    bool safeOuter = AICombatBoss.IsCompanionNoAssistSafe(
                        o.pos.x, o.pos.z, _followHost.X, _followHost.Y, _followHost.HostHuntMobile, hasTarget, tx, ty);
                    _followHost.HostHuntSafeStand = safeOuter;
                    needNoAssistEscape = !safeOuter
                        && AICombatBoss.ShouldSearchCompanionNoAssistEscape(
                            o.pos.x, o.pos.z, _followHost.X, _followHost.Y, _followHost.HostHuntMobile, hasTarget, tx, ty,
                            out noAssistUseLocal, out noAssistAnchorX, out noAssistAnchorY);
                }
                else if (standActive)
                {
                    bool safeStand = AICombatBoss.IsCompanionMobileHuntSafeStand(
                        o.pos.x, o.pos.z, _followHost.X, _followHost.Y, hasTarget, tx, ty);
                    _followHost.HostHuntSafeStand = safeStand;
                    needMobileStand = !safeStand
                        && AICombatBoss.NeedsCompanionMobileHuntStandMove(o.pos.x, o.pos.z, _followHost.X, _followHost.Y, hasTarget, tx, ty);
                }

                if (needNoAssistEscape || needMobileStand)
                {
                    bool keepRunningStand = cur != null && cur.IsWalkSkill && cur.IsWalkOnly
                        && MoveRunState.TryParseDigTile(curKey, out int curSx, out int curSy)
                        && (needNoAssistEscape
                            ? AICombatBoss.IsCompanionNoAssistSafe(curSx, curSy, _followHost.X, _followHost.Y, _followHost.HostHuntMobile, hasTarget, tx, ty)
                            : AICombatBoss.IsCompanionMobileHuntSafeStand(curSx, curSy, _followHost.X, _followHost.Y, hasTarget, tx, ty));
                    if (keepRunningStand)
                    {
                        _followHost.HostHuntStandKey = curKey;
                    }
                    else
                    {
                        AITileReader reader = tr;
                        if (reader == null || !reader.Ok)
                        {
                            try { reader = new AITileReader(server); tr = reader; } catch { reader = null; }
                        }
                        if (reader != null && reader.Ok)
                        {
                            bool IsOpenTile(int cx, int cy) => AIHomeCost.Live(server, reader, new int2(cx, cy), o.pos, null) >= 0;
                            bool IsClearLine(int cx, int cy) => IsOpenTile(cx, cy) && !AICombatSense.Blocked(reader, o.pos.xz, new float2(cx, cy));

                            var standCands = new (int x, int y)[4];
                            var triedCands = new HashSet<long>();
                            int addedCount = 0;
                            float nowStand = Time.realtimeSinceStartup;
                            string standLabel = needNoAssistEscape ? "보스 사냥 위험 구역 이탈 대기 자리" : "보스 동행 안전 대기 자리";
                            for (int pass = 0; pass < 2 && addedCount < 2; pass++)
                            {
                                Func<int, int, bool> pred = pass == 0 ? (Func<int, int, bool>)IsClearLine : IsOpenTile;
                                int count = needNoAssistEscape
                                    ? AICombatBoss.TryPickCompanionNoAssistSafeCandidates(
                                        o.pos.x, o.pos.z, _followHost.X, _followHost.Y, _followHost.HostHuntMobile, hasTarget, tx, ty, pred, standCands, 4,
                                        noAssistUseLocal ? noAssistAnchorX : float.NaN,
                                        noAssistUseLocal ? noAssistAnchorY : float.NaN)
                                    : AICombatBoss.TryPickCompanionBossStandCandidates(
                                        o.pos.x, o.pos.z, _followHost.X, _followHost.Y, hasTarget, tx, ty, pred, standCands, 4);
                                for (int ci = 0; ci < count && addedCount < 3; ci++)
                                {
                                    int sx = standCands[ci].x;
                                    int sy = standCands[ci].y;
                                    long ck = ((long)sx << 32) ^ (uint)sy;
                                    if (!triedCands.Add(ck)) continue;
                                    string standKey = $"dig:{sx},{sy}";
                                    if (AIWayLayer.Choices.WayLost(standKey) || MoveScriptRowExcluded(standKey, nowStand)) continue;
                                    var standTile = new int2(sx, sy);
                                    foreach (var step in AheadPlan(standTile, walkOnly: true)) yield return step;
                                    var standPlan = PlanC(server, player, standTile, out _, walkOnly: true);
                                    if (standPlan != null)
                                    {
                                        if (string.IsNullOrEmpty(_followHost.HostHuntStandKey))
                                            _followHost.HostHuntStandKey = standKey;
                                        if (standKey != curKey)
                                        {
                                            var cand = AIApproach.WalkCandidate(standTile, standLabel, true, walkOnly: true);
                                            cand.bossStand = true;
                                            lFollow.Add(cand);
                                        }
                                        addedCount++;
                                    }
                                }
                            }
                        }
                    }
                }
                if (_buildingJob != null) _buildingJob.FollowHost = _followHost;
            }
            // follow: the resolved follow target (host or AI teammate) or visible teammates (explore goal). One stable key per
            // player ("follow:<entity>"; the walk re-aims as they move, so choosing it again continues it).
            foreach (var p in mates)
            {
                if (p.maxHealth > 0 && p.health <= 0) continue;
                if (p.dist <= 3f && !(Goal.kind == GoalKind.Follow && p.entity == _followHost.Entity && FollowSkill.NeedsLandDisembark(server, player, p.pos))) continue;
                string k = "follow:" + p.entity.Index;
                if (k == curKey) continue;
                bool isTarget = Goal.kind == GoalKind.Follow && _followHost.Known && p.entity == _followHost.Entity;
                if (isTarget && !AIBoat.IsRiding(server, player) && !AIBoat.HasBagBoat(server, player))
                {
                    int2 hostTile = AIBody.TileOf(p.pos);
                    if (AIBoat.WaterAt(server, player, hostTile))
                    {
                        var caps = EnsureFillCaps();
                        if (caps?.IsSeaWideWater?.Invoke(hostTile.x, hostTile.y) == true)
                        {
                            foreach (var dir in AIBoat.Dirs)
                            {
                                int2 side = hostTile + dir;
                                if (!AITravel.KnownWater(side)) continue;
                                foreach (var step in PreparePlan(server, player, side)) yield return step;
                                var sidePlan = PlanC(server, player, side, out _);
                                if (AIBrain.CanUseDirectMovePlan(sidePlan))
                                {
                                    AIBoat.ClearBlock();
                                    break;
                                }
                                if (AITunnel.LastBlockKind == AITunnelSearch.PlanBlockKind.SeaNeedsBoat)
                                    AIBoat.NoteBlock(hostTile);
                            }
                        }
                    }
                }
                // Records walls along a failed follow route and offers shared destination approach when direct follow is blocked.
                bool wayLost = isTarget && AIWayLayer.Choices.WayLost(k);
                bool directBlocked = isTarget && (wayLost || MoveScriptRowExcluded(k, Time.realtimeSinceStartup) || MoveScriptFollowVisibleCapped());
                if (directBlocked)
                {
                    int2 ht = AIBody.TileOf(p.pos);
                    foreach (var step in PreparePlan(server, player, ht)) yield return step;
                    if (wayLost)
                    {
                        var bp = PlanC(server, player, ht, out _);
                        if (bp != null) foreach (var w in bp.walls) if (!S._pathBlockers.Contains((w.p.x, w.p.y))) S._pathBlockers.Add((w.p.x, w.p.y));
                        S._pathBlockerGoal = "따라가기";
                        AIPlayerSpikeMod.Log($"BRAIN: follow way to ({ht.x},{ht.y}) failed; blocked cells on the dig route: {(bp == null ? "no route" : bp.walls.Count.ToString())}");
                    }
                    string walkWhy = AIPlaceGoal.WalkTo(server, player, curKey, ht, p.name, "따라가려고", lFollow);
                    _followHost.DestWhy = walkWhy ?? "";
                    if (_buildingJob != null) _buildingJob.FollowHost = _followHost;
                }
                lFollow.Add(new AICandidate { kind = "follow", key = k, entity = p.entity, tile = AIBody.TileOf(p.pos), targetLabel = p.name, progress = isTarget,
                    offScreen = false });
            }
            // Off-screen follow target uses the shared destination walk route.
            if (Goal.kind == GoalKind.Follow && _followHost.Known && !_followHost.Visible
                && AITeammates.Target(server, player, Goal.where, out Entity te, out float3 tp, out string tn, out bool _, out bool live, out float seenAt))
            {
                float hd = math.distance(o.pos.xz, tp.xz);
                int2 ht = AIBody.TileOf(tp);
                if (hd > 3f)
                {
                    foreach (var step in PreparePlan(server, player, ht)) yield return step;
                    string walkWhy = AIPlaceGoal.WalkTo(server, player, curKey, ht, tn, "따라가려고", lFollow);
                    _followHost.DestWhy = walkWhy ?? "";
                    if (_buildingJob != null) _buildingJob.FollowHost = _followHost;
                }
            }
            yield return 0;
        }
    }
}
