// AIMaintenance.Report — the upper report's maintenance_observation (and the action model's maintenance line): what reading it
// changes first (ReportGather) and the line drawn after (ReportDraw).
using System;
using Unity.Entities;

public static partial class AIMaintenance
{
    public static string Report(World world, Entity player) => ReportDraw(world, player, ReportGather(world, player));

    // This member's state for the world (Sync) with its pending records settled (ObservePending). 결함 8: the result sentence of
    // another goal is not carried; under a repair / upgrade goal it is judged again here, so the first report of the goal already
    // says what it lacks (the action judgement may not have run yet). Returns how the line uses the last result (AIMaintenanceRules.LastResultUse).
    public static int ReportGather(World world, Entity player)
    {
        var s = Sync(world, player); ObservePending(world, player, s);
        var goal = AIGoals.Goal;
        bool runs = goal != null && goal.IsReal, cost = AIMaintenanceRules.CostGoal(runs && goal.kind == GoalKind.Maintenance, goal?.mode);
        int use = AIMaintenanceRules.LastResultUse(s.LastResultRev, AIGoals.GoalRevision, runs, cost, false);
        if (use == AIMaintenanceRules.LastRecheck && !AIBrain.MaintenanceScriptOwnsCandidates)
        {
            try { ExactCandidate(world, player, null, "", AILife.ForGoal(goal)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("maintenance: report recheck failed", e); }
            use = AIMaintenanceRules.LastResultUse(s.LastResultRev, AIGoals.GoalRevision, runs, cost, true);
            // a candidate was found (it writes nothing): the old sentence is dropped, so this goal is judged here once
            if (use == AIMaintenanceRules.LastHide) s.LastResult = "";
        }
        return use;
    }

    // The line from this member's state as ReportGather left it (use: its result), read only.
    public static string ReportDraw(World world, Entity player, int use)
    {
        if (!States.TryGetValue(AIAgent.Cur, out var s)) s = new State { World = world, Player = player };
        return AIMaintenanceRules.ReportText(s.Pending == null ? null : PendingText(s.Pending), s.Repair == null ? null : PendingText(s.Repair), s.Salvage == null ? null : SalvageText(s.Salvage),
            use == AIMaintenanceRules.LastShow ? s.LastResult : "");
    }
}
