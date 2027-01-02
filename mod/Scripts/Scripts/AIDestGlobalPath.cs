// Game-side per-agent state and background worker bridge for global walk-only destination search.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static class AIDestGlobalPath
{
    private const int StepUnits = 64;
    private static readonly int2[] Cardinals = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };

    private sealed class DestGlobalSlot
    {
        public int GoalRev = -1;
        public int2 Target;
        public int2 StartAt;
        public bool AvoidFled;
        public bool ExemptAvoid;
        public bool MovingTarget;
        public long ZonesHash;
        public int SeenAt;
        public int WalkOpenRevAt, WalkChangedRevAt;
        public float ReadyAt;
        public bool ExemptNearDest;
        public DestGlobalLook Look;
        public readonly List<(int x, int y)> Stands = new List<(int x, int y)>();
        public float LookAt = -99f;
        public int LookFrames;
        public double LookMs;
        public float WaitStartAt = -99f;
        public int WaitGoalRev = -1;
        public DestGlobalKind ReadyKind;
        public int ZoneShutSpotId = -1;
        public int2 ReadyEnd;
        public int ReadySteps = -1;
        public float ReadyFrontierDist = float.MaxValue;
        public float ReadyStartDist;
        public List<int2> ReadyRoute;
        public List<bool> ReadyModes;
        public bool HasBoat, RidingBoat;
        public float NextCooldownExpiry = float.MaxValue;
        public float ErrorAt = -99f;
        public string RunningKey = "";
        public bool RunningIsFrontier;
        public int2 RunningEnd;
        public readonly Dictionary<long, float> FailedFrontiers = new Dictionary<long, float>();
        public readonly Dictionary<long, float> FailedDirects = new Dictionary<long, float>();
    }

    private static readonly Dictionary<string, DestGlobalSlot> _states = new Dictionary<string, DestGlobalSlot>(StringComparer.Ordinal);
    private static readonly AIHomeMap.BlockPool _pool = new AIHomeMap.BlockPool();
    private static readonly Func<int, int, bool> _seen = (x, y) => AITravel.MapState(new int2(x, y)) != AITravel.MapUnknown;
    private static readonly Func<int, int, int> _cost = (x, y) => AIHomeCost.Map(new int2(x, y));
    private static readonly Func<int, int, bool> _door = (x, y) => AIEdge.PassDoorTile(new int2(x, y));

    private static string AgentId => AIAgent.Cur?.Id ?? "";
    private static long TileKey(int x, int y) => ((long)x << 32) ^ (uint)y;

    private static DestGlobalSlot SlotOf(string id)
    {
        string k = id ?? "";
        if (!_states.TryGetValue(k, out var slot))
            _states[k] = slot = new DestGlobalSlot();
        return slot;
    }

    private static void CancelLook(DestGlobalSlot slot)
    {
        if (slot?.Look == null) return;
        slot.Look.Release();
        slot.Look = null;
    }

    private static void ClearReady(DestGlobalSlot slot)
    {
        if (slot == null) return;
        slot.ReadyKind = DestGlobalKind.None;
        slot.ZoneShutSpotId = -1;
        slot.ReadyEnd = default;
        slot.ReadySteps = -1;
        slot.ReadyFrontierDist = float.MaxValue;
        slot.ReadyStartDist = 0f;
        slot.ReadyRoute = null;
        slot.NextCooldownExpiry = float.MaxValue;
    }

    private static bool IsFrontierCooling(DestGlobalSlot slot, int x, int y, float now)
    {
        long k = TileKey(x, y);
        return slot.FailedFrontiers.TryGetValue(k, out float until) && now < until;
    }

    private static bool IsDirectCooling(DestGlobalSlot slot, int x, int y, float now)
    {
        long k = TileKey(x, y);
        return slot.FailedDirects.TryGetValue(k, out float until) && now < until;
    }

    private static void PruneCooling(Dictionary<long, float> map, float now)
    {
        if (map.Count == 0) return;
        List<long> drop = null;
        foreach (var kv in map)
        {
            if (now >= kv.Value)
            {
                if (drop == null) drop = new List<long>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) map.Remove(drop[i]);
    }

    internal static (int x, int y, int r)[] Zones(World server, Entity player, int2 destTile, bool avoidFled, bool exemptAvoid)
    {
        var baseZones = exemptAvoid ? null : AIWalkStep.AvoidZonesFor?.Invoke();
        var fledZones = avoidFled ? TunnelSkill.ExtraAvoidZonesNowFor(server, player, destTile) : null;
        return TunnelSkill.MergeAvoidZones(baseZones, fledZones);
    }

    internal static bool HasWork(World server, Entity player, float now)
    {
        if (!_states.TryGetValue(AgentId, out var slot) || slot.Look == null) return false;
        if (server == null || !server.IsCreated || player == Entity.Null || !server.EntityManager.Exists(player))
            return false;
        if (!AIBrain.MoveScriptGoal || slot.GoalRev != AIGoals.GoalRevision)
        {
            CancelLook(slot);
            return false;
        }
        int2 me = AIBoat.StandTile(server, player);
        var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, AIBrain.Goal.kind, AIBrain.DestApproachOn);
        var fledZones = policy.avoidFled ? TunnelSkill.ExtraAvoidZonesForPolicy(server, player, slot.Target,
            policy.exemptNearDest, policy.allyX, policy.allyY) : null;
        var zones = TunnelSkill.MergeAvoidZones(slot.ExemptAvoid ? null : AIWalkStep.AvoidZonesFor?.Invoke(), fledZones);
        long zHash = AITravelRules.AvoidZonesHash(zones);
        if (DestGlobalRules.ShouldCancelSearch(
            slot.GoalRev, AIGoals.GoalRevision,
            slot.Target.x, slot.Target.y,
            policy.hasAllyPos ? (int)math.round(policy.allyX) : slot.Target.x,
            policy.hasAllyPos ? (int)math.round(policy.allyY) : slot.Target.y, slot.MovingTarget,
            slot.ZonesHash, zHash,
            slot.ExemptAvoid, slot.ExemptAvoid,
            slot.AvoidFled, policy.avoidFled, slot.ExemptNearDest, policy.exemptNearDest,
            slot.StartAt.x, slot.StartAt.y, me.x, me.y, true,
            slot.HasBoat, AIBoat.HasAnyBoatOption(server, player), slot.RidingBoat, AIBoat.IsRiding(server, player)))
        {
            CancelLook(slot);
            return false;
        }
        return slot.Look != null;
    }

    internal static double Work(double allowMs)
    {
        string id = AgentId;
        if (!_states.TryGetValue(id, out var slot) || slot.Look == null) return 0d;
        var sw = Stopwatch.StartNew();
        float now = Time.realtimeSinceStartup;
        try
        {
            using (AIFrameProf.S("dest.global"))
            {
                bool done = false;
                while (!done && sw.Elapsed.TotalMilliseconds < allowMs)
                    done = slot.Look.Step(StepUnits);
                slot.LookFrames++;
                slot.LookMs += sw.Elapsed.TotalMilliseconds;
                if (done)
                {
                    var look = slot.Look;
                    slot.Look = null;
                    DestGlobalKind kind = look.Kind;
                    List<int2> route = null;
                    if (kind == DestGlobalKind.Direct || kind == DestGlobalKind.Frontier)
                    {
                        route = look.Route(look.EndTile.x, look.EndTile.y);
                        slot.ReadyModes = look.RouteOnBoat;
                        if (route == null || route.Count == 0)
                            kind = look.ZoneShut ? DestGlobalKind.ZoneShut : DestGlobalKind.NoWay;
                    }
                    slot.ReadyKind = kind;
                    slot.ReadyAt = now;
                    slot.ZoneShutSpotId = kind == DestGlobalKind.ZoneShut ? look.ZoneShutSpotId : -1;
                    slot.ReadyEnd = new int2(look.EndTile.x, look.EndTile.y);
                    slot.ReadySteps = kind == DestGlobalKind.Direct || kind == DestGlobalKind.Frontier ? look.Steps : -1;
                    slot.ReadyFrontierDist = kind == DestGlobalKind.Frontier ? look.FrontierDist : (kind == DestGlobalKind.Direct ? 0f : float.MaxValue);
                    slot.ReadyStartDist = look.StartDist;
                    slot.ReadyRoute = route;
                    slot.WaitStartAt = -99f;
                    slot.NextCooldownExpiry = kind == DestGlobalKind.NoWay || kind == DestGlobalKind.ZoneShut
                        ? DestGlobalRules.EarliestExpiry(slot.LookAt, slot.FailedFrontiers, slot.FailedDirects)
                        : float.MaxValue;
                    int tiles = look.Tiles;
                    bool capped = look.Capped;
                    look.Release();
                    float destDist = kind == DestGlobalKind.Direct ? 0f : (kind == DestGlobalKind.Frontier ? slot.ReadyFrontierDist : slot.ReadyStartDist);
                    AIPlayerSpikeMod.Log($"DEST-GLOBAL-READY agent={id} kind={kind} steps={slot.ReadySteps} end=({slot.ReadyEnd.x},{slot.ReadyEnd.y}) destDist={destDist:F1} tiles={tiles} frames={slot.LookFrames} ms={slot.LookMs:F1} capped={(capped ? 1 : 0)}");
                    if (kind == DestGlobalKind.Direct || kind == DestGlobalKind.Frontier)
                        AIBrain.MoveScriptWake("먼 목적지 전역 보행 경로 찾음");
                }
            }
        }
        catch (Exception e)
        {
            slot.ErrorAt = now;
            slot.WaitStartAt = -99f;
            CancelLook(slot);
            ClearReady(slot);
            slot.ReadyKind = DestGlobalKind.Error;
            AIPlayerSpikeMod.LogError("dest global path: search failed", e);
        }
        return sw.Elapsed.TotalMilliseconds;
    }

    private static void BuildStands(World server, Entity player, GoalKind moveStep, bool workApproach, int2 destTile, int2 me,
        List<(int x, int y)> stands)
    {
        stands.Clear();
        void AddStand(int2 t) => stands.Add((t.x, t.y));

        if (!workApproach && moveStep == GoalKind.Home)
        {
            if (AIBase.BaseStand(server, player, out int2 baseStand))
                AddStand(baseStand);
            if (AITravel.KnownWalkable(destTile))
                AddStand(destTile);
            return;
        }

        if (!workApproach && moveStep == GoalKind.Goto)
        {
            var resolved = AIPlaceGoal.LastStandsFor(destTile);
            if (resolved == null && AIPlaces.Parse(AIBrain.Goal.where, out var pr, out _)
                && AIPlaceGoal.Resolve(server, player, pr, out var pt) == null)
                resolved = pt?.Stands;
            if (resolved != null && resolved.Count > 0)
            {
                for (int i = 0; i < resolved.Count; i++) AddStand(resolved[i]);
                return;
            }
        }

        if (!workApproach && moveStep == GoalKind.Follow)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                for (int dy = -2; dy <= 2; dy++)
                {
                    int2 t = destTile + new int2(dx, dy);
                    if (dx * dx + dy * dy <= 4 && !t.Equals(me) && AITravel.KnownWalkable(t)) AddStand(t);
                }
            }
            if (stands.Count == 0 && !destTile.Equals(me)) AddStand(destTile);
            return;
        }

        AddStand(destTile);
        for (int i = 0; i < Cardinals.Length; i++)
        {
            int2 n = destTile + Cardinals[i];
            if (AITravel.KnownWalkable(n)) AddStand(n);
        }
    }

    internal static void PrepareAndAddRow(
        World server, Entity player,
        MoveRunFacts f,
        int2 destTile, string destLabel,
        bool hasFullInWindow,
        List<AICandidate> cands, List<MoveRow> rows,
        string runningKey, float now,
        out DestGlobalFacts facts)
    {
        facts = null;
        if (server == null || !server.IsCreated || player == Entity.Null) return;
        string id = AgentId;
        var slot = SlotOf(id);
        int2 me = AIBoat.StandTile(server, player);
        GoalKind moveStep = f.Step;
        bool workApproach = f.WorkApproach;
        int cheb = math.cmax(math.abs(destTile - me));
        bool follow = !workApproach && moveStep == GoalKind.Follow;
        if (cheb <= AIWindowLeg.Radius && hasFullInWindow)
        {
            CancelLook(slot);
            ClearReady(slot);
            slot.WaitStartAt = -99f;
            return;
        }

        var stands = slot.Stands;
        if (!follow)
        {
            BuildStands(server, player, moveStep, workApproach, destTile, me, stands);
            if (DestGlobalRules.AlreadyAtStand(me, stands))
            {
                CancelLook(slot);
                ClearReady(slot);
                slot.WaitStartAt = -99f;
                return;
            }
        }

        bool exemptAvoid = moveStep == GoalKind.Grave && !workApproach;
        bool avoidFled = f.AvoidFled;
        bool exemptNearDest = f.ExemptNearDest;
        bool movingTarget = !workApproach && (moveStep == GoalKind.Follow || moveStep == GoalKind.Hunt);
        var baseZones = exemptAvoid ? null : AIWalkStep.AvoidZonesFor?.Invoke();
        var fledZones = avoidFled ? TunnelSkill.ExtraAvoidZonesForPolicy(server, player, destTile, exemptNearDest, f.HostX, f.HostY) : null;
        var zones = TunnelSkill.MergeAvoidZones(baseZones, fledZones);
        int BlockedSpot(int x, int y) => AIWayLayer.Memory.BlockingFledSpotId(fledZones, x, y, me);
        long zonesHash = AITravelRules.AvoidZonesHash(zones);
        long fledSig = fledZones != null ? AITravelRules.AvoidZonesHash(fledZones) : 0L;
        int goalRev = AIGoals.GoalRevision;
        int observed = AITravel.ObservedCount;
        int walkOpenRev = AITravel.WalkOpenRev;
        int walkChangedRev = AITravel.WalkChangedRev;

        if (avoidFled && fledZones != null && fledZones.Length > 0 && AIBrain.IsMoveFledGuardActive(destTile, fledSig, now))
        {
            CancelLook(slot);
            ClearReady(slot);
            slot.WaitStartAt = -99f;
            facts = new DestGlobalFacts
            {
                Kind = DestGlobalKind.ZoneShut,
                ZoneShutSpotId = AIBrain.MoveFledGuardSpotId(destTile),
                StartDist = DestGlobalRules.Dist(me.x, me.y, destTile.x, destTile.y),
            };
            return;
        }

        if (DestGlobalRules.IsErrorCooling(slot.ErrorAt, now))
        {
            slot.WaitStartAt = -99f;
            facts = new DestGlobalFacts { Kind = DestGlobalKind.Error, StartDist = DestGlobalRules.Dist(me.x, me.y, destTile.x, destTile.y) };
            return;
        }
        if (slot.ReadyKind == DestGlobalKind.Error)
            ClearReady(slot);

        if (slot.Look != null)
        {
            if (DestGlobalRules.ShouldCancelSearch(
                slot.GoalRev, goalRev,
                slot.Target.x, slot.Target.y, destTile.x, destTile.y, movingTarget,
                slot.ZonesHash, zonesHash,
                slot.ExemptAvoid, exemptAvoid,
                slot.AvoidFled, avoidFled, slot.ExemptNearDest, exemptNearDest,
                slot.StartAt.x, slot.StartAt.y, me.x, me.y, true,
                slot.HasBoat, AIBoat.HasAnyBoatOption(server, player), slot.RidingBoat, AIBoat.IsRiding(server, player)))
            {
                CancelLook(slot);
            }
            else
            {
                float waitElapsed = DestGlobalRules.AdvanceWaitStart(ref slot.WaitStartAt, ref slot.WaitGoalRev, goalRev, now);
                facts = new DestGlobalFacts
                {
                    Kind = DestGlobalKind.Searching,
                    StartDist = slot.Look.StartDist,
                    SearchElapsed = waitElapsed,
                };
                return;
            }
        }

        List<int2> rejoinedRoute = null;
        if (slot.ReadyKind != DestGlobalKind.None)
        {
            bool runningActiveFrontier = slot.ReadyKind == DestGlobalKind.Frontier
                && !string.IsNullOrEmpty(runningKey)
                && runningKey == slot.RunningKey
                && slot.RunningIsFrontier
                && slot.ReadyRoute != null;
            bool invalid = DestGlobalRules.ShouldInvalidateCache(
                slot.GoalRev, goalRev,
                slot.Target.x, slot.Target.y, destTile.x, destTile.y, movingTarget,
                slot.ZonesHash, zonesHash,
                slot.ExemptAvoid, exemptAvoid,
                slot.AvoidFled, avoidFled, slot.ExemptNearDest, exemptNearDest,
                slot.StartAt.x, slot.StartAt.y, me.x, me.y,
                slot.SeenAt, observed,
                slot.ReadyKind, slot.ReadyAt, now,
                slot.WalkOpenRevAt, walkOpenRev, slot.WalkChangedRevAt, walkChangedRev,
                checkMoveDistance: !runningActiveFrontier, searchHasBoat: slot.HasBoat, hasBoat: AIBoat.HasAnyBoatOption(server, player),
                searchRidingBoat: slot.RidingBoat, ridingBoat: AIBoat.IsRiding(server, player));
            if (!invalid && now >= slot.NextCooldownExpiry)
                invalid = true;
            if (!invalid && (slot.ReadyKind == DestGlobalKind.Direct || slot.ReadyKind == DestGlobalKind.Frontier))
            {
                rejoinedRoute = slot.ReadyRoute != null
                    ? DestGlobalRules.RouteFrom(slot.ReadyRoute, me, DestGlobalRules.RejoinTiles)
                    : null;
                if (rejoinedRoute == null || rejoinedRoute.Count == 0)
                    invalid = true;
            }
            if (invalid)
            {
                ClearReady(slot);
                rejoinedRoute = null;
            }
        }

        if (slot.ReadyKind == DestGlobalKind.None)
        {
            PruneCooling(slot.FailedFrontiers, now);
            PruneCooling(slot.FailedDirects, now);
            if (follow) BuildStands(server, player, moveStep, workApproach, destTile, me, stands);
            slot.GoalRev = goalRev;
            slot.Target = destTile;
            slot.StartAt = me;
            slot.HasBoat = AIBoat.HasAnyBoatOption(server, player);
            slot.RidingBoat = AIBoat.IsRiding(server, player);
            slot.AvoidFled = avoidFled;
            slot.ExemptAvoid = exemptAvoid;
            slot.MovingTarget = movingTarget;
            slot.ZonesHash = zonesHash;
            slot.SeenAt = observed;
            slot.WalkOpenRevAt = walkOpenRev;
            slot.WalkChangedRevAt = walkChangedRev;
            slot.ExemptNearDest = exemptNearDest;
            slot.LookAt = now;
            slot.LookFrames = 0;
            slot.LookMs = 0d;
            slot.Look = new DestGlobalLook(
                (me.x, me.y),
                (destTile.x, destTile.y),
                stands,
                _seen, _cost, _door,
                zones,
                noInWindowRoute: !hasFullInWindow,
                isFrontierCooling: (x, y) => IsFrontierCooling(slot, x, y, now),
                isDirectCooling: (x, y) => IsDirectCooling(slot, x, y, now),
                pool: _pool, blockingFledSpot: fledZones == null ? null : (Func<int, int, int>)BlockedSpot,
                boat: AIBoat.GlobalOptions(server, player, destTile));
            AIPlayerSpikeMod.Log($"DEST-GLOBAL-START agent={id} goal={moveStep} dest=({destTile.x},{destTile.y}) stands={stands.Count} avoidFled={(avoidFled ? 1 : 0)} exemptAvoid={(exemptAvoid ? 1 : 0)}");
            float waitElapsed = DestGlobalRules.AdvanceWaitStart(ref slot.WaitStartAt, ref slot.WaitGoalRev, goalRev, now);
            facts = new DestGlobalFacts
            {
                Kind = DestGlobalKind.Searching,
                StartDist = slot.Look.StartDist,
                SearchElapsed = waitElapsed,
            };
            return;
        }

        slot.WaitStartAt = -99f;
        facts = new DestGlobalFacts
        {
            Kind = slot.ReadyKind,
            ZoneShutSpotId = slot.ZoneShutSpotId,
            IsFrontier = slot.ReadyKind == DestGlobalKind.Frontier,
            EndX = slot.ReadyEnd.x,
            EndY = slot.ReadyEnd.y,
            Steps = slot.ReadySteps,
            FrontierDist = slot.ReadyFrontierDist,
            StartDist = slot.ReadyStartDist,
        };

        if ((slot.ReadyKind == DestGlobalKind.Direct || slot.ReadyKind == DestGlobalKind.Frontier) && rejoinedRoute != null)
        {
            string key = DestGlobalRules.KeyOf(slot.ReadyEnd.x, slot.ReadyEnd.y);
            if (key == runningKey) return;
            string label = !string.IsNullOrEmpty(destLabel) ? destLabel : $"({destTile.x},{destTile.y})";
            cands.Add(new AICandidate
            {
                kind = "destfarwalk",
                key = key,
                tile = slot.ReadyEnd,
                farRoute = rejoinedRoute,
                farRouteOnBoat = AIBoat.RouteModes(slot.ReadyModes, rejoinedRoute),
                farIsFrontier = slot.ReadyKind == DestGlobalKind.Frontier,
                farAvoidFled = avoidFled || follow,
                farExemptAvoid = exemptAvoid,
                farGoalTile = destTile,
                progress = true,
                targetLabel = label,
            });
            rows.Add(new MoveRunRow
            {
                Kind = "destfarwalk",
                Key = key,
                ExKey = key,
                X = slot.ReadyEnd.x,
                Y = slot.ReadyEnd.y,
                Progress = true,
                WalkOnly = true,
                Route = rejoinedRoute,
                DestFar = true,
                DestFarFrontier = slot.ReadyKind == DestGlobalKind.Frontier,
                DestFarGoalX = destTile.x,
                DestFarGoalY = destTile.y,
                DestSteps = rejoinedRoute.Count,
                DestWalls = 0,
                Dist = math.distance((float2)me, (float2)slot.ReadyEnd),
            });
        }
    }

    internal static string Stale(World server, Entity player, AICandidate c)
    {
        if (c == null || c.farRoute == null || c.farRoute.Count == 0) return "먼 목적지 경로 없음";
        if (!AIBoat.KnownEnd(c))
        {
            Invalidate();
            return "먼 목적지 끝 칸이 지금 걸을 수 없는 곳";
        }
        int2 me = AIBoat.StandTile(server, player);
        if (DestGlobalRules.RouteFrom(c.farRoute, me, DestGlobalRules.RejoinTiles) == null)
        {
            Invalidate();
            return "먼 목적지 경로에서 벗어남";
        }
        return null;
    }

    internal static void Started(string key, bool isFrontier, int2 endTile)
    {
        var slot = SlotOf(AgentId);
        slot.RunningKey = key ?? "";
        slot.RunningIsFrontier = isFrontier;
        slot.RunningEnd = endTile;
    }

    internal static void WalkEnded(AISkill s, float now)
    {
        if (s == null || !MoveRunState.IsDestFarKey(s.Key)) return;
        string id = AgentId;
        if (!_states.TryGetValue(id, out var slot)) return;
        AIPlayerSpikeMod.Log($"DEST-GLOBAL-END agent={id} key={s.Key} status={s.Status} why='{s.Reason}'");
        bool wasFrontier = slot.RunningKey == s.Key && slot.RunningIsFrontier;
        int2 endTile = slot.RunningKey == s.Key
            ? slot.RunningEnd
            : (MoveRunState.TryParseDestFarTile(s.Key, out int kx, out int ky) ? new int2(kx, ky) : default);
        if (slot.RunningKey == s.Key)
        {
            slot.RunningKey = "";
            slot.RunningIsFrontier = false;
        }
        if (s.Status == SkillStatus.Failed || s.Status == SkillStatus.Cancelled)
        {
            bool hazardCancel = s.Status == SkillStatus.Cancelled && HazardStepSkill.IsHazardCancelReason(s.Reason);
            if (wasFrontier && !hazardCancel)
                slot.FailedFrontiers[TileKey(endTile.x, endTile.y)] = now + DestGlobalRules.FrontierFailCooldownSeconds;
            else if (s.Status == SkillStatus.Failed)
                slot.FailedDirects[TileKey(endTile.x, endTile.y)] = now + DestGlobalRules.DirectFailCooldownSeconds;
            CancelLook(slot);
            ClearReady(slot);
        }
        else if (s.Status == SkillStatus.Done && wasFrontier)
        {
            CancelLook(slot);
            ClearReady(slot);
        }
    }

    internal static void Invalidate()
    {
        if (!_states.TryGetValue(AgentId, out var slot)) return;
        CancelLook(slot);
        ClearReady(slot);
    }

    internal static void Reset()
    {
        string id = AgentId;
        if (_states.TryGetValue(id, out var slot))
        {
            CancelLook(slot);
            ClearReady(slot);
            slot.FailedFrontiers.Clear();
            slot.FailedDirects.Clear();
            slot.WaitStartAt = -99f;
            slot.WaitGoalRev = -1;
            slot.RunningKey = "";
            slot.RunningIsFrontier = false;
            _states.Remove(id);
        }
    }
}
