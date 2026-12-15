// AIPlanner — the answer's "farm_plan": "again": any member asks the base design for the main base's farm plan made again for the
// seeds now (AIBasePlan.FarmMemberAsk → BasePlanBrain.FarmMemberAsk: the host gap, the 4 an hour). The farm facts tell the member
// when the plan has no tile for its seeds (AIFarmPlotBook.SeedsUnfit); what came of the ask, and later the judgement's end, go to the member's next reports.
using Unity.Entities;

public static partial class AIPlanner
{
    private static void ApplyFarmPlanAsk(World server, Entity player, PlanAnswer an, bool talkOnly)
    {
        if (an == null || !an.FarmPlanAgain) return;
        if (talkOnly)
        {
            AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} farm_plan again not asked (stale answer)");
            NoteRejected("farm_plan: 오래된 답이라 밭 계획 다시를 요청하지 않음");
            return;
        }
        var mine = new System.Collections.Generic.List<string>();   // the asking member's own seeds: the words of a refused ask name them
        foreach (var x in AIFarm.SeedsInBag(server, player)) if (x.count > 0 && !mine.Contains(x.id.ToString())) mine.Add(x.id.ToString());
        var done = AIBasePlan.FarmMemberAsk(server, AIAgent.Cur, mine);
        AIPlayerSpikeMod.Log($"PLANNER: report #{_reqReport} farm_plan again: {BasePlanFarmWords.AskText(done)}");
        AddEventRecord(EventRecord.PolicyFarmPlanAsk(done, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);
    }
}
