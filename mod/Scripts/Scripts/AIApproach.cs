using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static class AIApproach
{
    public static TunnelPlan FirstCached(World server, Entity player, IList<int2> stands, out int2 stand, out string why, bool walkOnly = false) =>
        AIApproachSearch.FirstOfThree<int2, TunnelPlan>(
            stands,
            (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: walkOnly),
            out stand, out why,
            AIBrain.CanUseApproachPlan,
            AIBrain.ApproachRouteRejectWhy);

    internal static TunnelPlan FirstCached(World server, Entity player, IList<int2> stands, out int2 stand, out string why, AITunnel.MaterialPlans materialPlans, bool walkOnly = false)
    {
        using (var shared = materialPlans == null && stands != null && stands.Count > 1 ? new AIBrain.SyncBatchScope() : null)
            return AIApproachSearch.FirstOfThree<int2, TunnelPlan>(
                stands,
                (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: walkOnly, materialPlans: materialPlans, syncBatch: shared),
                out stand, out why);
    }

    public static TunnelPlan FirstCachedWithUnseen(World server, Entity player, IList<int2> stands, out int2 stand, out string why, out bool unseenBlocked)
    {
        using (var shared = stands != null && stands.Count > 1 ? new AIBrain.SyncBatchScope() : null)
        {
            var plan = AIApproachSearch.FirstOfThreeCapped<int2, TunnelPlan>(stands,
                (int2 tile, out string note, out bool unseen) => AIBrain.PlanCWithUnseen(server, player, tile, out note, out unseen, syncBatch: shared),
                out stand, out why, out bool anyUnseen,
                AIBrain.CanUseApproachPlan,
                AIBrain.ApproachRouteRejectWhy,
                p => p.nearFront || p.front.Unseen || p.frontFacts.Unknown > 0);
            unseenBlocked = plan == null && anyUnseen;
            return plan;
        }
    }

    public static AICandidate WalkCandidate(int2 stand, string what, bool progress, WalkTargetKind walkTarget = WalkTargetKind.None, bool walkOnly = false) =>
        new AICandidate { kind = "dig", key = $"dig:{stand.x},{stand.y}", tile = stand, digWall = false, digWalkOnly = walkOnly, digArrive = AIPlaces.StandWalkArrive, targetLabel = what, walkTarget = walkTarget, progress = progress };
}
