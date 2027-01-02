using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal sealed class DestApproachArea
{
    public string Id { get; set; }
    public Func<bool> OwnsGoal { get; set; }
    public Func<World, Entity, AIObservation, string, DestApproachProbe> Probe { get; set; }
    public Action<World, Entity, DestApproachProbe> OnEnter { get; set; }
    public Action<World, Entity, DestApproachProbe> OnHandback { get; set; }
    public Action<World, Entity, float, DestApproachBlock> OnBlocked { get; set; }
}

public static partial class AIBrain
{
    private static List<DestApproachArea> _approachAreas;
    private static bool _approachBuiltinsRegistered;
    private static readonly Dictionary<string, DestApproachState> _destApproach = new Dictionary<string, DestApproachState>(StringComparer.Ordinal);
    private static readonly Dictionary<string, (int goalRev, int2 tile)> _destApproachChestPin = new Dictionary<string, (int, int2)>(StringComparer.Ordinal);

    static partial void RegisterExtraDestApproachAreas();
    static partial void RegisterFarmDestApproachArea();

    private static List<DestApproachArea> EnsureDestApproachAreas()
    {
        if (_approachAreas == null) _approachAreas = new List<DestApproachArea>();
        if (!_approachBuiltinsRegistered)
        {
            _approachBuiltinsRegistered = true;
            RegisterCraftDestApproachArea();
            RegisterFarmDestApproachArea();
            RegisterExtraDestApproachAreas();
        }
        return _approachAreas;
    }

    internal static void RegisterDestApproachArea(DestApproachArea area)
    {
        if (area == null || string.IsNullOrWhiteSpace(area.Id)) return;
        var list = EnsureDestApproachAreas();
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, area.Id, StringComparison.Ordinal))
            {
                list[i] = area;
                return;
            }
        }
        list.Add(area);
    }

    internal static bool HasDestApproachArea(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var list = EnsureDestApproachAreas();
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Id, id, StringComparison.Ordinal)) return true;
        return false;
    }

    private static DestApproachArea FindDestApproachAreaById(string areaId)
    {
        if (string.IsNullOrWhiteSpace(areaId)) return null;
        var list = EnsureDestApproachAreas();
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Id, areaId, StringComparison.Ordinal)) return list[i];
        return null;
    }

    private static DestApproachArea FindOwningDestApproachArea()
    {
        var list = EnsureDestApproachAreas();
        for (int i = 0; i < list.Count; i++)
        {
            var area = list[i];
            if (area.OwnsGoal != null && area.OwnsGoal()) return area;
        }
        return null;
    }

    private static DestApproachState GetDestApproachState(string memberId = null)
    {
        string id = memberId ?? AIAgent.Cur?.Id ?? "";
        if (!_destApproach.TryGetValue(id, out var st))
        {
            st = new DestApproachState();
            _destApproach[id] = st;
        }
        return st;
    }

    internal static bool TryGetActiveDestApproach(out DestApproachState st)
    {
        if (_destApproach.TryGetValue(AIAgent.Cur?.Id ?? "", out st) && st.Active && st.GoalRev == AIGoals.GoalRevision)
            return true;
        st = null;
        return false;
    }

    internal static bool DestApproachOn => TryGetActiveDestApproach(out _);

    internal static bool DestApproachWalkOnly => TryGetActiveDestApproach(out var st) && st.WalkOnly;

    internal static bool IsDestApproachReplanPending() => AIPlanner.ReplanPending;

    internal static bool IsHostUserCommandRunning()
        => AIBody.PeekCurrent() is AISkill cur && cur.Status == SkillStatus.Running && cur.UserCommand;

    // True when an active destination approach currently owns movement steering on the body.
    internal static bool DestApproachOwnsBody =>
        TryGetActiveDestApproach(out _)
        && MoveScriptInCharge
        && !AIDetonate.Waiting
        && !IsHostUserCommandRunning();

    // True when s is the walk the active destination approach steers: the approach owns the body and s is the destination walk
    // (a dig: key) or the run the move rules committed to under this goal revision. A meal, a reflex or any other skill is not.
    internal static bool DestApproachOwnsSkill(AISkill s)
    {
        if (s == null || string.IsNullOrEmpty(s.Key) || !DestApproachOwnsBody) return false;
        if (s.Key.StartsWith("warp_src:", StringComparison.Ordinal) || s is WarpUnlockSkill) return true;
        if (MoveRunState.DestWalkKey(s.Key) || MoveRunState.IsDestFarKey(s.Key)) return true;
        return _msRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.St != null && run.GoalRev == AIGoals.GoalRevision && run.St.CommitRunKey == s.Key;
    }

    // True only when a walk-only destination approach actively owns the body (excluding combat, detonate wait, and host commands).
    internal static bool DestApproachWalkOnlyForBody =>
        DestApproachOwnsBody && DestApproachWalkOnly;

    internal static bool DestApproachDest(out int2 dest, out string label)
    {
        if (TryGetActiveDestApproach(out var st))
        {
            dest = new int2(st.X, st.Y);
            label = !string.IsNullOrWhiteSpace(st.TargetLabel) ? st.TargetLabel : $"({st.X},{st.Y})";
            return true;
        }
        dest = default;
        label = "";
        return false;
    }

    internal static string DestApproachDestWhy()
        => TryGetActiveDestApproach(out var st) ? (st.RouteWhy ?? "") : "";

    internal static void DestApproachClear()
    {
        string id = AIAgent.Cur?.Id ?? "";
        if (_destApproach.TryGetValue(id, out var st)) st.Clear();
        _destApproachChestPin.Remove(id);
        AIMoveTacticClient.AbortForCurrent();
    }

    internal static void SetDestApproachChestPin(int goalRev, int2 tile)
    {
        string id = AIAgent.Cur?.Id ?? "";
        _destApproachChestPin[id] = (goalRev, tile);
    }

    internal static bool PeekDestApproachChestPin(int goalRev, out int2 pin)
    {
        string id = AIAgent.Cur?.Id ?? "";
        if (_destApproachChestPin.TryGetValue(id, out var entry))
        {
            if (entry.goalRev == goalRev) { pin = entry.tile; return true; }
            _destApproachChestPin.Remove(id);
        }
        pin = default;
        return false;
    }

    internal static void ClearDestApproachChestPin()
    {
        string id = AIAgent.Cur?.Id ?? "";
        _destApproachChestPin.Remove(id);
    }

    internal static bool IsDestApproachExhausted(string targetKey)
    {
        if (string.IsNullOrEmpty(targetKey)) return false;
        return _destApproach.TryGetValue(AIAgent.Cur?.Id ?? "", out var st)
            && st.GoalRev == AIGoals.GoalRevision
            && st.ExhaustedKeys.Contains(targetKey);
    }

    internal static void NotifyDestApproachProgress(string targetKey = null)
    {
        if (_destApproach.TryGetValue(AIAgent.Cur?.Id ?? "", out var st) && st.GoalRev == AIGoals.GoalRevision)
            AIDestApproachRules.NotifyProgress(st, targetKey);
    }

    internal static void DestApproachAway(string member)
    {
        if (_destApproach.TryGetValue(member ?? "", out var st))
        {
            if (st.Active && st.GoalRev == AIGoals.GoalRevision && !st.WasAway)
            {
                st.WasAway = true;
                AIPlayerSpikeMod.Log($"DEST-APPROACH away elapsed={st.NoCloserElapsed:F1}s best={st.BestDist:F1} target={st.TargetKey}");
            }
            AIDestApproachRules.Away(st);
        }
    }

    private static void StopNonWalkOnlySkillForDestApproach(World server, Entity player)
    {
        if (!DestApproachWalkOnlyForBody) return;
        var cur = AIBody.PeekCurrent();
        if (cur == null || cur.Status != SkillStatus.Running || cur.IsWalkOnly || cur.UserCommand) return;
        if (cur is BreakSkill grBk && grBk.IsGrave) return;
        string key = cur.Key ?? "";
        bool canDig = cur.CanDigOrFill || MoveRunState.DestWalkKey(key) || key.StartsWith("follow:", StringComparison.Ordinal);
        if (!canDig) return;
        if (server != null && server.IsCreated && player != Entity.Null)
            AIBody.Stop(server, player, Time.realtimeSinceStartup, "기지 안 벽 보호(WalkOnly) 접근 시작");
    }

    private static float TryDestApproachDist(World server, Entity player, int tx, int ty, AIObservation o = null)
    {
        try
        {
            if (o != null) return math.distance(o.pos.xz, new float2(tx, ty));
            if (server != null && server.IsCreated && player != Entity.Null && server.EntityManager.Exists(player))
                return math.distance(AIBody.Pos(server, player).xz, new float2(tx, ty));
        }
        catch { }
        return -1f;
    }

    // Activates destination approach on explicit request from a domain during candidate generation.
    internal static bool RequestDestApproach(World server, Entity player, string areaId, in DestApproachProbe request, bool triggerRebuild = true)
    {
        var area = FindDestApproachAreaById(areaId);
        if (area == null)
        {
            AIPlayerSpikeMod.LogError($"dest approach: RequestDestApproach for unregistered area '{areaId}'");
            return false;
        }
        var st = GetDestApproachState();
        int rev = AIGoals.GoalRevision;
        string prevTarget = st.Active && st.GoalRev == rev ? (st.TargetKey ?? "") : "";
        float distNow = TryDestApproachDist(server, player, request.X, request.Y);
        bool active = AIDestApproachRules.ActivateRequest(st, rev, area.Id, in request, distNow, out bool entered, out bool reentryExhausted, replanPending: IsDestApproachReplanPending());
        if (reentryExhausted)
        {
            AIMoveTacticClient.AbortForCurrent();
            AIPlayerSpikeMod.Log($"DEST-APPROACH reentry-exhausted: area={area.Id} goal='{Goal?.Text}' target={request.TargetKey} rev={rev}");
            return false;
        }
        if (!active) return false;
        if (entered || !string.Equals(prevTarget, st.TargetKey ?? "", StringComparison.Ordinal))
            AIMoveTacticClient.AbortForCurrent();
        if (st.WalkOnly) StopNonWalkOnlySkillForDestApproach(server, player);
        if (entered)
        {
            if (area.OnEnter != null)
            {
                try { area.OnEnter(server, player, request); }
                catch (PreparationChanged) { throw; }
                catch (Exception e) { AIPlayerSpikeMod.LogError($"dest approach: OnEnter failed ({area.Id})", e); }
            }
            AIPlayerSpikeMod.Log($"DEST-APPROACH on (request): area={st.AreaId} goal='{Goal?.Text}' target={st.TargetKey} dest=({st.X},{st.Y}) walkOnly={(st.WalkOnly ? 1 : 0)} rev={rev}");
            if (triggerRebuild)
            {
                _needCall = true;
                _needReason = "작업 목적지 접근 시작";
            }
        }
        return true;
    }

    // Explicit handback for request-only consumers without a probe, preserving same-generation exhaustion and clocks.
    internal static bool HandbackDestApproach(string areaId, string targetKey = null)
    {
        var area = FindDestApproachAreaById(areaId);
        if (area == null)
        {
            AIPlayerSpikeMod.LogError($"dest approach: HandbackDestApproach for unregistered area '{areaId}'");
            return false;
        }
        var st = GetDestApproachState();
        int rev = AIGoals.GoalRevision;
        if (!st.Active || st.GoalRev != rev || !string.Equals(st.AreaId, area.Id, StringComparison.Ordinal))
            return false;
        string prevTarget = st.TargetKey;
        if (!AIDestApproachRules.Handback(st, rev, targetKey)) return false;
        AIMoveTacticClient.AbortForCurrent();
        AIPlayerSpikeMod.Log($"DEST-APPROACH off: reason=handback-request area={area.Id} goal='{Goal?.Text}' target={prevTarget} rev={rev}");
        return true;
    }

    // Evaluates the active goal's destination approach probe once per candidate build.
    internal static void UpdateDestApproach(World server, Entity player, AIObservation o)
    {
        var st = GetDestApproachState();
        int rev = AIGoals.GoalRevision;
        var area = FindOwningDestApproachArea();
        if (area == null)
        {
            if (st.GoalRev != rev) { st.Clear(); st.GoalRev = rev; AIMoveTacticClient.AbortForCurrent(); }
            else if (st.Active)
            {
                string prevArea = st.AreaId;
                string prevKey = st.TargetKey;
                AIDestApproachRules.Deactivate(st);
                AIMoveTacticClient.AbortForCurrent();
                AIPlayerSpikeMod.Log($"DEST-APPROACH off: reason=area-lost area={prevArea} goal='{Goal?.Text}' target={prevKey} rev={rev}");
            }
            return;
        }
        if (area.Probe == null)
        {
            if (st.GoalRev != rev) { st.Clear(); st.GoalRev = rev; }
            return;
        }

        string stickyKey = st.GoalRev == rev && st.Active ? (st.TargetKey ?? "") : "";
        DestApproachProbe probe;
        try
        {
            probe = area.Probe(server, player, o, stickyKey);
            if (probe.Eligible && !probe.CanActNow && !probe.WarpPreferred)
            {
                var tile = new int2(probe.X, probe.Y);
                probe.WarpPreferred = probe.WarpDirect.Dist > 0
                    ? AIWarpRuntime.HasAdvantageousWarp(server, player, tile, probe.WarpDirect.Dist, probe.WarpDirect.Seconds, probe.RouteSteps < 0)
                    : AIWarpRuntime.HasAdvantageousWarp(server, player, tile, probe.RouteSteps < 0);
            }
        }
        catch (PreparationChanged)
        {
            throw;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"dest approach: probe failed ({area.Id})", e);
            return;
        }

        float distNow = probe.Eligible ? TryDestApproachDist(server, player, probe.X, probe.Y, o) : -1f;
        bool was = st.Active;
        string prevActiveKey = was && st.GoalRev == rev ? (st.TargetKey ?? "") : "";
        bool alreadyExhausted = !string.IsNullOrEmpty(probe.TargetKey) && st.GoalRev == rev && st.ExhaustedKeys.Contains(probe.TargetKey);
        bool nowOn = AIDestApproachRules.BeginBuild(st, rev, area.Id, in probe, distNow, out bool entered, out bool handedBack, out bool reentryExhausted, replanPending: IsDestApproachReplanPending());
        if (entered || handedBack || reentryExhausted || nowOn != was
            || (nowOn && !string.Equals(prevActiveKey, st.TargetKey ?? "", StringComparison.Ordinal)))
            AIMoveTacticClient.AbortForCurrent();
        if (nowOn && st.WalkOnly)
            StopNonWalkOnlySkillForDestApproach(server, player);
        if (reentryExhausted)
        {
            string probeKey = probe.TargetKey ?? "";
            float elapsed = 0f, bestDist = -1f;
            if (!string.IsNullOrEmpty(probeKey) && st.KeyClocks.TryGetValue(probeKey, out var clock))
            {
                elapsed = clock.NoCloserElapsed;
                bestDist = clock.BestDist;
            }
            string blocked = AIStallText.Targets(AIStallText.SplitTargets(_blockNote));
            string blockWhy = AIDestApproachRules.FormatReentryReason(probe.Prefix, probe.TargetLabel, probe.X, probe.Y,
                AIDestApproachRules.MaxNoProgressReentries, bestDist, distNow, blocked);
            AIPlayerSpikeMod.Log($"DEST-APPROACH-BLOCKED: area={area.Id} cause=reentry elapsed={elapsed:F1}s best={bestDist:F1} target={probeKey}: {blockWhy}");
            if (was)
            {
                string offReason = AIDestApproachRules.OffReason(in probe, reentryExhausted, alreadyExhausted);
                AIPlayerSpikeMod.Log($"DEST-APPROACH off: reason={offReason} area={area.Id} goal='{Goal?.Text}' target={probe.TargetKey} steps={probe.RouteSteps} rev={rev}");
            }
            var block = new DestApproachBlock
            {
                AreaId = area.Id,
                Cause = DestApproachCause.Reentry,
                Why = blockWhy,
                X = probe.X,
                Y = probe.Y,
                TargetKey = probeKey,
                TargetLabel = probe.TargetLabel ?? "",
                StationId = probe.StationId ?? "",
                ElapsedSeconds = elapsed,
                BestDist = bestDist,
            };
            if (_building != null)
            {
                st.HasPendingBlock = true;
                st.PendingBlockGoalRev = rev;
                st.PendingBlock = block;
                throw new PreparationChanged("dest approach reentry exhausted");
            }
            DispatchDestApproachBlocked(server, player, Time.realtimeSinceStartup, block);
            return;
        }
        if (entered && area.OnEnter != null)
        {
            try { area.OnEnter(server, player, probe); }
            catch (PreparationChanged) { throw; }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"dest approach: OnEnter failed ({area.Id})", e); }
        }
        else if (handedBack)
        {
            if (string.Equals(area.Id, "craft", StringComparison.Ordinal)
                && Goal != null && ChestErrandGoal(Goal.kind)
                && (probe.RouteSteps >= 0 || probe.CanActNow))
            {
                SetDestApproachChestPin(rev, new int2(probe.X, probe.Y));
            }
            if (area.OnHandback != null)
            {
                try { area.OnHandback(server, player, probe); }
                catch (PreparationChanged) { throw; }
                catch (Exception e) { AIPlayerSpikeMod.LogError($"dest approach: OnHandback failed ({area.Id})", e); }
            }
        }
        if (!nowOn && !reentryExhausted && probe.Eligible && string.Equals(area.Id, "craft", StringComparison.Ordinal))
        {
            if (probe.RouteSteps >= 0)
                ConsumeReadyUnseenErrandFail(st, rev, probe, distNow);
            else if (!probe.DirectNamed && probe.HasAlternative)
                ReleaseUnseenErrandFailForAlternative(st, rev, probe, distNow);
        }
        if (nowOn != was)
        {
            string offReason = AIDestApproachRules.OffReason(in probe, reentryExhausted, alreadyExhausted);
            AIPlayerSpikeMod.Log(nowOn
                ? $"DEST-APPROACH on: area={st.AreaId} goal='{Goal?.Text}' target={st.TargetKey} dest=({st.X},{st.Y}) steps={probe.RouteSteps} walkOnly={(st.WalkOnly ? 1 : 0)} rev={rev}"
                : $"DEST-APPROACH off: reason={offReason} area={area.Id} goal='{Goal?.Text}' target={probe.TargetKey} steps={probe.RouteSteps} rev={rev}");
        }
    }

    // Advances the no-closer timer on every brain frame while destination approach is steering movement.
    internal static void DestApproachFrame(World server, Entity player, float now)
    {
        if (!DestApproachOwnsBody || MoveScriptPeerGraveWaiting || !TryGetActiveDestApproach(out var st))
        {
            DestApproachAway(AIAgent.Cur?.Id);
            return;
        }
        float dist = TryDestApproachDist(server, player, st.X, st.Y);
        if (dist < 0f) return;
        if (st.WasAway)
        {
            st.WasAway = false;
            AIPlayerSpikeMod.Log($"DEST-APPROACH resume elapsed={st.NoCloserElapsed:F1}s best={st.BestDist:F1} target={st.TargetKey}");
        }
        if (st.WalkOnly)
            StopNonWalkOnlySkillForDestApproach(server, player);
        bool wasExhausted = AIDestApproachRules.IsNoCloserExhausted(st);
        AIDestApproachRules.TickProgress(st, dist, now);
        if (!wasExhausted && AIDestApproachRules.IsNoCloserExhausted(st))
        {
            _needCall = true;
            _needReason = "목적지 접근 미접근 시간 상한 도달";
        }
    }

    // Consumes a reentry exhaustion block queued during an incremental build once outside preparation.
    internal static bool FlushPendingDestApproachBlock(World server, Entity player, float now)
    {
        if (!_destApproach.TryGetValue(AIAgent.Cur?.Id ?? "", out var st) || !st.HasPendingBlock)
            return false;
        if (st.PendingBlockGoalRev != AIGoals.GoalRevision)
        {
            st.HasPendingBlock = false;
            st.PendingBlock = default;
            st.PendingBlockGoalRev = -1;
            return false;
        }
        if (IsDestApproachReplanPending() || AIDetonate.Waiting || StepScriptBlockedByCombat || IsHostUserCommandRunning())
            return false;
        var block = st.PendingBlock;
        st.HasPendingBlock = false;
        st.PendingBlock = default;
        st.PendingBlockGoalRev = -1;
        DispatchDestApproachBlocked(server, player, now, block);
        return true;
    }

    // Dispatches an exhausted destination approach to its owning domain's blocked handler.
    internal static void DispatchDestApproachBlocked(World server, Entity player, float now, DestApproachBlock block)
    {
        var area = FindDestApproachAreaById(block.AreaId) ?? FindOwningDestApproachArea();
        if (area?.OnBlocked != null)
        {
            try { area.OnBlocked(server, player, now, block); }
            catch (PreparationChanged) { throw; }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"dest approach: OnBlocked failed ({area.Id})", e); }
            return;
        }
        AIPlayerSpikeMod.LogError($"dest approach: no OnBlocked handler registered for area '{block.AreaId}'");
    }

    internal static bool CanUseApproachPlan(TunnelPlan plan)
        => plan != null && AIDestApproachRules.CanUseApproachRoute(true, plan.partial, plan.ShutLeg, plan.noCloser, plan.FrontAtEdge, plan.nearFront);

    internal static bool CanUseDirectMovePlan(TunnelPlan plan)
        => plan != null && AIDestApproachRules.CanUseDirectMoveRoute(
            true, plan.partial, plan.ShutLeg, plan.noCloser, plan.FrontAtEdge, plan.nearFront,
            plan.front.Unseen || plan.front.UnseenFound);

    internal static string ApproachRouteRejectWhy(TunnelPlan plan, string fallbackWhy)
        => AIDestApproachRules.FormatRouteRejectWhy(plan != null, plan != null && plan.noCloser, plan != null && plan.ShutLeg, plan?.frontWords, fallbackWhy);

    private static void RegisterCraftDestApproachArea()
    {
        RegisterDestApproachArea(new DestApproachArea
        {
            Id = "craft",
            OwnsGoal = () => CraftScriptGoal,
            Probe = CraftDestApproachProbe,
            OnEnter = CraftDestApproachOnEnter,
            OnHandback = CraftDestApproachOnHandback,
            OnBlocked = CraftScriptBlockFromApproach,
        });
    }

    private static bool IsCraftWorkSkill(AISkill cur)
    {
        if (cur == null) return false;
        if (cur is InventorySkill || cur is CraftSkill || cur is SmeltSkill
            || cur is PlaceSkill || cur is PlaceTilesSkill || cur is CookSkill
            || (cur is HoeFloorSkill && !(cur.Key ?? "").StartsWith(MoveRunState.MoveHoeKeyHead, StringComparison.Ordinal)))
            return true;
        if (cur is WaitSkill)
        {
            string key = cur.Key ?? "";
            if (key.StartsWith("smeltwait", StringComparison.Ordinal) || key.StartsWith("cookwait", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsRunningCraftWorkSkill()
    {
        var cur = AIBody.Current;
        return cur != null && cur.Status == SkillStatus.Running && IsCraftWorkSkill(cur);
    }

    // Returns true for craft, maintenance, or farm work skills that suppress destination-approach probing while running.
    internal static bool IsDestApproachWorkSkill(AISkill cur)
        => IsCraftWorkSkill(cur) || IsMaintWorkSkill(cur) || IsFarmWorkSkill(cur);

    private static bool AllowChestForApproach(int2 tile)
    {
        if (!AIBase.ErrandFailedFor(Goal)) return true;
        return AIBase.TryMatchErrandUnseenFail(Goal, tile, out _) && !IsDestApproachExhausted($"chest:{tile.x},{tile.y}");
    }

    private static bool HasTeamStationAlternative(World server, Entity player, AIObservation o, ObjectID stationKind)
    {
        if (stationKind == ObjectID.None || !AIPlanShare.TeamOn(AIShare.Registry, AIAgent.Cur.Name)) return false;
        if (!string.IsNullOrEmpty(Goal?.where)) return false;
        var sb = AIShare.StandingBase(o.pos.x, o.pos.z);
        var tried = CraftScriptTeamTried();
        var ofKind = AIShare.StationsOfKind(stationKind.ToString()).FindAll(b => !b.Pot && (tried == null || !tried.Contains(b.Key)));
        var s = AIPlanShare.TeamStationToSee(ofKind, AIShare.MyKeys(), sb.X, sb.Y, AIShareRules.BaseChestRadius, o.pos.x, o.pos.z);
        if (s == null) return false;
        var plan = AIApproach.FirstCached(server, player, AICraft.StandTilesFor(server, player, new AIMemory.Station { id = stationKind, tile = new int2(s.X, s.Y) }), out _, out _);
        return CanUseApproachPlan(plan);
    }

    private static bool HasBagPlaceSpotAlternative(World server, Entity player, ObjectID item)
    {
        if (item == ObjectID.None) return false;
        var pp = AIBasePlanPlace.ProbePlanSlot(server, player, item);
        if (pp.Handled) return pp.CanActNow || pp.RouteSteps >= 0 || pp.Waiting;
        return AIPlaceSpot.Candidates(server, player, item, "", "", true, out _, out _, false, null, false, null, false).Count > 0;
    }

    // the goals whose chest errand's unseen walk failure the approach takes over: store / take and look / sort_chest
    private static bool ChestErrandGoal(GoalKind kind) => kind == GoalKind.Store || kind == GoalKind.Take || kind == GoalKind.Look || kind == GoalKind.SortChest;

    private static void CraftDestApproachOnEnter(World server, Entity player, DestApproachProbe probe)
    {
        if (Goal == null || !ChestErrandGoal(Goal.kind)) return;
        var tile = new int2(probe.X, probe.Y);
        if (!AIBase.TryMatchErrandUnseenFail(Goal, tile, out string failKey)) return;
        AIBase.ClearErrandFailFor(Goal, tile);
        CraftScriptReleaseDefer(failKey);
        AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff enter: goal='{Goal.Text}' target={probe.TargetKey} released='{failKey}'");
    }

    private static void CraftDestApproachOnHandback(World server, Entity player, DestApproachProbe probe)
    {
        if (probe.CanActNow || probe.RouteSteps < 0) return;
        int released = 0;
        bool usedStands = false;
        if (!string.IsNullOrEmpty(probe.StationId) && Enum.TryParse(probe.StationId, out ObjectID stationId) && stationId != ObjectID.None)
        {
            var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = stationId, tile = new int2(probe.X, probe.Y) });
            if (stands != null && stands.Count > 0)
            {
                usedStands = true;
                for (int i = 0; i < stands.Count; i++)
                    if (CraftScriptReleaseDefer($"dig:{stands[i].x},{stands[i].y}"))
                        released++;
            }
        }
        if (!usedStands)
        {
            for (int dx = -2; dx <= 2; dx++)
                for (int dy = -2; dy <= 2; dy++)
                    if (CraftScriptReleaseDefer($"dig:{probe.X + dx},{probe.Y + dy}"))
                        released++;
        }
        if (released > 0)
            AIPlayerSpikeMod.Log($"DEST-APPROACH craft handback: goal='{Goal?.Text}' target={probe.TargetKey} released dig fail-rest={released} around=({probe.X},{probe.Y})");
    }

    private static void ConsumeReadyUnseenErrandFail(DestApproachState st, int rev, in DestApproachProbe probe, float distNow)
    {
        if (Goal == null || !ChestErrandGoal(Goal.kind)) return;
        var tile = new int2(probe.X, probe.Y);
        if (!AIBase.TryMatchErrandUnseenFail(Goal, tile, out string failKey)) return;
        bool replanPending = IsDestApproachReplanPending();
        if (AIDestApproachRules.RecordUnseenHandback(st, rev, probe.TargetKey, distNow, replanPending))
        {
            AIBase.ClearErrandFailFor(Goal, tile);
            CraftScriptReleaseDefer(failKey);
            SetDestApproachChestPin(rev, tile);
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff ready: goal='{Goal.Text}' target={probe.TargetKey} released='{failKey}'");
        }
        else if (replanPending)
        {
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff deferred (replan pending): goal='{Goal.Text}' target={probe.TargetKey} rev={rev}");
        }
        else
        {
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff exhausted: goal='{Goal.Text}' target={probe.TargetKey} rev={rev}");
        }
    }

    private static void ReleaseUnseenErrandFailForAlternative(DestApproachState st, int rev, in DestApproachProbe probe, float distNow)
    {
        if (Goal == null || Goal.kind != GoalKind.Store) return;
        var tile = new int2(probe.X, probe.Y);
        if (!AIBase.TryMatchErrandUnseenFail(Goal, tile, out string failKey)) return;
        bool replanPending = IsDestApproachReplanPending();
        if (AIDestApproachRules.RecordUnseenHandback(st, rev, probe.TargetKey, distNow, replanPending))
        {
            AIBase.ClearErrandFailFor(Goal, tile);
            CraftScriptReleaseDefer(failKey);
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff alt: goal='{Goal.Text}' target={probe.TargetKey} released='{failKey}'");
        }
        else if (replanPending)
        {
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff alt deferred (replan pending): goal='{Goal.Text}' target={probe.TargetKey} rev={rev}");
        }
        else
        {
            AIPlayerSpikeMod.Log($"DEST-APPROACH unseen-handoff alt exhausted: goal='{Goal.Text}' target={probe.TargetKey} rev={rev}");
        }
    }

    // A look / sort_chest goal's approach probe: its picked chest (the one DirectChestPin keeps for the goal revision, as the
    // errand row uses). No probe once the run has its end, while its errand runs, or when no chest is picked.
    private static DestApproachProbe DirectChestApproachProbe(World server, Entity player)
    {
        int rev = AIGoals.GoalRevision;
        if (_csRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var run) && run.GoalRev == rev && run.DirectEnd != DirectEndKind.None) return default;
        if (IsDirectSkillRunningFor(Goal.kind, rev) || AIPlanner.HasPendingStopFor(Goal)) return default;
        if (!DirectChestPin(server, player, rev, out int2 tile, out _)) return default;
        return AIInventoryMenu.ProbeChestPointApproach(server, player, tile, AllowChestForApproach);
    }

    private static DestApproachProbe CraftDestApproachProbe(World server, Entity player, AIObservation o, string stickyTargetKey)
    {
        var p = new DestApproachProbe();
        if (!(Goal != null && Goal.IsReal && !Goal.byCode && !IsRunningCraftWorkSkill()))
            return p;
        var obs = o ?? AIObservation.Take(server, player, false);
        AIBasePlanPlace.ScriptFacts(out string planWait, out _);
        bool hasPlanWait = !string.IsNullOrEmpty(planWait);

        switch (Goal.kind)
        {
            case GoalKind.Store:
                return AIInventoryMenu.ProbeStoreApproach(server, player, obs, Goal, stickyTargetKey,
                    hasPlanWait || AIBase.HasStorePrepAlternative(server, player, obs, Goal), IsDestApproachExhausted, AllowChestForApproach);
            case GoalKind.Take:
                return AIInventoryMenu.ProbeTakeApproach(server, player, obs, Goal, stickyTargetKey, IsDestApproachExhausted, AllowChestForApproach);
            case GoalKind.Look: case GoalKind.SortChest:
                return DirectChestApproachProbe(server, player);
            case GoalKind.Craft:
                return AICraft.EvaluateCraftApproach(server, player, obs, Goal, stickyTargetKey, hasPlanWait, IsDestApproachExhausted,
                    sk => HasTeamStationAlternative(server, player, obs, sk), sk => { var pp = AIBasePlanPlace.ProbePlanSlot(server, player, sk); return pp.Handled && (pp.CanActNow || pp.RouteSteps >= 0 || pp.Waiting); });
            case GoalKind.Smelt:
                return AISmelt.EvaluateSmeltApproach(server, player, obs, Goal, stickyTargetKey, IsDestApproachExhausted);
            case GoalKind.Place:
                return AIPlaceGoal.EvaluatePlaceApproach(server, player, obs, Goal, stickyTargetKey,
                    CraftScriptPlaceFails(), CraftScriptParams.For(AIAgent.Cur.Id).PlaceTileFails);
            case GoalKind.Pickup:
                return AIPlaceGoal.EvaluatePickupApproach(server, player, obs, Goal, stickyTargetKey);
            case GoalKind.ClearFloor:
                return AIClearFloor.EvaluateApproach(server, player, obs, Goal, stickyTargetKey);
            case GoalKind.Cook:
                return AICook.EvaluateCookApproach(server, player, obs, Goal, stickyTargetKey, hasPlanWait, IsDestApproachExhausted,
                    () => HasBagPlaceSpotAlternative(server, player, ObjectID.CookingPot));
            default:
                return p;
        }
    }
}
