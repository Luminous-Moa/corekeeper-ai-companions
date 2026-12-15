// Read-only gather root for report observation facts and craft preparation facts.
using System;
using System.Collections.Generic;
using Unity.Entities;

internal static class AIReportObsGather
{
    internal static ReportObsFacts ObsFactsGather(World server, Entity player, ReportFacts f)
    {
        var roots = new List<string>();
        if (f != null && f.Goal != null && f.Goal.Real)
        {
            if (!string.IsNullOrEmpty(f.Goal.Item) && f.Goal.Item != "null") roots.Add(f.Goal.Item);
            if (!string.IsNullOrEmpty(f.Goal.Second) && f.Goal.Second != "null") roots.Add(f.Goal.Second);
        }
        var planAndExtra = AIPlanner.PeekPlanAndExtraItems();
        for (int i = 0; i < planAndExtra.Count; i++) roots.Add(planAndExtra[i]);
        var planItems = AIReportRelevance.PlanItems(roots);

        var expedition = AIExpedition.PeekUpperObs(planItems, f?.PreparedExpeditionLimits, f != null ? f.OwnedMiningToolLevel : 0);
        var life = AILife.PeekUpperObs();
        var goal = AIGoals.PeekObs();
        var execution = AIBrain.PeekExecutionObs(AIBrain.DigExploreSummary(server, player));
        var prep = AIBrain.PeekPrepFacts(
            f != null && f.PlanShortActiveOwnsGoal,
            f != null ? f.PlanShortCurrentMissing : null);

        return new ReportObsFacts(expedition, life, goal, execution, prep);
    }
}
