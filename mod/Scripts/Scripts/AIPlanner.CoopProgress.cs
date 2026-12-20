using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    internal static List<CoopView> BuildCoopViews(World server, string memberId, float now)
    {
        var views = CoopSnapshotFor(memberId, now);
        bool hasMePos = TryReadMemberSpatial(server, memberId, out float3 myPos, out _);
        foreach (var view in views)
        {
            if (view.Role != "requester" && view.Role != "ready" && view.Role != "partner") continue;
            var req = _coopBoard.FindRequest(view.Id);
            if (req == null || req.IsClosed) continue;

            bool active = req.State == CoopState.Active;
            bool escort = req.Kind == CoopKind.Escort;
            var peers = escort && !active ? new List<string>() : req.Partners();
            if (escort && !active)
            {
                foreach (var response in req.Responses.Values)
                    if (response.State == CoopPeerState.Ready) peers.Add(response.MemberId);
            }
            if (peers.Count == 0 || (memberId != req.ById && !peers.Contains(memberId))) continue;

            view.Progress.Add(ReadCoopProgress(server, req, req.ById, memberId, hasMePos, myPos));
            foreach (string id in peers)
            {
                if (memberId != req.ById && memberId != id) continue;
                view.Progress.Add(ReadCoopProgress(server, req, id, memberId, hasMePos, myPos));
            }
        }
        return views;
    }

    private static bool TryReadMemberSpatial(World server, string id, out float3 pos, out bool alive)
    {
        pos = default;
        alive = true;
        try
        {
            var agent = AIAgent.ById(id);
            if (server == null || !server.IsCreated || agent == null || !AIPlayerSpikeMod.IsJoined(agent)) return false;
            var entity = AIPlayerSpikeMod.ServerPlayerOf(agent);
            var em = server.EntityManager;
            if (entity == Entity.Null || !em.Exists(entity)) return false;
            if (em.HasComponent<HealthCD>(entity)) alive = AITeammates.IsTargetAlive(server, entity);
            pos = AIBody.Pos(server, entity);
            return !float.IsNaN(pos.x) && !float.IsInfinity(pos.x) && !float.IsNaN(pos.z) && !float.IsInfinity(pos.z);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("coop: spatial lookup failed", e);
            return false;
        }
    }

    private static CoopProgressView ReadCoopProgress(
        World server, CoopRequest req, string id, string viewerId, bool hasViewerPos, float3 viewerPos)
    {
        var result = new CoopProgressView
        {
            MemberId = id,
            Who = MemberNameOf(id),
            Unknown = true,
        };
        try
        {
            var agent = AIAgent.ById(id);
            if (agent == null || !AIPlayerSpikeMod.IsJoined(agent)) return result;

            bool isSelf = string.Equals(id, viewerId, StringComparison.Ordinal);
            bool alive = true;
            if (TryReadMemberSpatial(server, id, out float3 peerPos, out alive) && !isSelf)
            {
                result.At = AIPlaces.TileId((int)math.round(peerPos.x), (int)math.round(peerPos.z));
                if (hasViewerPos)
                {
                    float d = math.distance(viewerPos.xz, peerPos.xz);
                    if (!float.IsNaN(d) && !float.IsInfinity(d))
                        result.Dist = (int)math.round(d);
                }
            }

            if (!alive)
            {
                result.Down = true;
                result.Wait = "down";
                result.Unknown = false;
                return result;
            }

            using (AIAgent.Enter(agent))
            {
                var state = agent.Peek<State>(AISlot.Planner);
                var goal = AIGoals.Goal;
                if (state == null || goal == null) return result;
                var plan = state.Plan;
                bool combat = AIBrain.InCombatNow;
                bool held = plan.IsHeld;
                var steps = held ? plan.HeldRest() : plan.Rest();
                // A paused or completed step stays at Index until Advance. A resumed held step restarts there.
                if (held) steps.Insert(0, plan.HeldStep);
                else if (plan.Active && (state._startCurrent || (state._planNext && plan.RestartStep != null
                    && ReferenceEquals(plan.RestartStep, plan.Current)))) steps.Insert(0, plan.Current);

                string goalWhere = goal.where;
                if (goal.IsReal && goal.kind == GoalKind.Grave && string.IsNullOrWhiteSpace(goalWhere))
                {
                    if (TryResolveActiveGrave(server, null, out int gx, out int gy, recovery: true))
                        goalWhere = AIPlaces.TileId(gx, gy);
                    else if (req.HasGraveLink && id == req.ById)
                        goalWhere = AIPlaces.TileId(req.GraveX, req.GraveY);
                }

                var current = goal.IsReal
                    ? new PlanStep(AIGoalKinds.Of(goal.kind).WireName, goal.item == ObjectID.None ? null : goal.item.ToString(),
                        goal.count, goalWhere, mode: goal.mode)
                    : null;
                bool itemHelp = req.Kind == CoopKind.Help && !string.IsNullOrEmpty(req.Item);
                bool visibleGoal = current != null && (!itemHelp || CoopItemStep(req, current));
                var next = new List<string>();
                for (int i = 0; i < steps.Count; i++)
                {
                    if (next.Count >= 2) break;
                    var step = steps[i];
                    bool show = req.Kind == CoopKind.Escort
                        ? true
                        : itemHelp ? CoopItemStep(req, step) : i == 0;
                    if (show) next.Add(CoopAction(step));
                }

                bool? followBlocked = goal.kind == GoalKind.Follow ? AIBrain.AppliedFollowBlocked : null;
                bool blocked = held ? !itemHelp || CoopItemStep(req, plan.HeldStep)
                    : visibleGoal && (goal.kind == GoalKind.Follow
                        ? followBlocked == true : !AIGoals.PeekObs().Blocked.IsEmpty);
                bool following = current?.Do == "follow";
                result.FollowUndecided = following && !followBlocked.HasValue;
                result.Deferred = combat;
                result.GoalVerb = current != null ? current.Do : (!goal.IsReal && state.HeldWatch ? "hold" : "");
                result.FollowingId = following ? (ResolveMemberId(current.Where) ?? "") : "";
                result.Now = visibleGoal ? CoopAction(current) : (!goal.IsReal && state.HeldWatch ? "hold" : "");
                result.Wait = combat ? "combat" : held ? "held" : plan.Paused != null ? "paused"
                    : blocked ? "blocked" : !goal.IsReal && state.HeldWatch ? "hold" : "";
                result.Next = next;
                result.MoreSteps = steps.Count > next.Count;
                result.Blocked = blocked;
                result.Unknown = false;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("coop: progress lookup failed", e); }
        return result;
    }

    private static bool CoopTarget(CoopRequest req, string where)
        => AICoopApply.StepWhereMatchesMember(where, req.ById, req.ByName, ResolveMemberId, AITeammates.NormalizeTargetWhere);

    private static bool CoopItemStep(CoopRequest req, PlanStep step)
    {
        if (step == null || string.IsNullOrEmpty(step.Item)) return false;
        if (!string.Equals(step.Item, req.Item, StringComparison.OrdinalIgnoreCase) && ValidateCoopItem(step.Item) != req.Item)
            return false;
        if (step.Do == "give") return CoopTarget(req, step.Where);
        if (step.Do == "farm") return step.Mode == "harvest";
        if (step.Do == "cook") return step.Mode == "take";
        return step.Do == "take" || step.Do == "gather" || step.Do == "craft" || step.Do == "smelt";
    }

    private static string CoopAction(PlanStep step)
    {
        string action = step.Do;
        if (step.Do == "maintain" && !string.IsNullOrEmpty(step.Mode)) action += " " + step.Mode;
        if (!string.IsNullOrEmpty(step.Item) && step.Item != "null"
            && AIGoalKinds.TryWire(step.Do, out var kind)
            && (AIGoalKinds.Of(kind).ItemMode != GoalItemMode.None || kind == GoalKind.Cook || kind == GoalKind.Farm))
            action += " " + step.Item;
        if (step.Do == "give" || step.Do == "follow")
            action += " " + (AITeammates.IsHostToken(step.Where) ? "host" : AITeammates.NormalizeTargetWhere(step.Where));
        else if ((step.Do == "goto" || step.Do == "recover_grave" || step.Do == "explore" || step.Do == "hunt")
            && !string.IsNullOrEmpty(step.Where))
            action += " " + step.Where;
        return action;
    }
}
